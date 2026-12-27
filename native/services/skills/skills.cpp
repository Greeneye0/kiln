// SPDX-License-Identifier: MIT
// gate: binder playerState (nodes: mod nodes in the game's skill tree and the saved unlocks' guard)
// gate: raw-function reads non-function code verification anchor skills/LoginResetCall
// kiln.skills: mod nodes in the game's own skill tree, and a guard for saved unlocks of nodes that are gone
// (kiln_skills.h; evidence docs/re/abilities.md section 4; symbols sigdb/symbols/server.d/skills.json, shared by the
// client).
//
//  - Definitions: every mod folder's skills/*.json ("gameTree": {"nodes": [...]}) at boot, the cache of code
//    definitions (<kiln>/data/skills/defined/<mod>.json) for mods in the load order, and define().
//  - TreeLoad detour: when a world's g38_skilltree::SkillTree is about to read its resource (data pointer 0), the
//    expanded SkillTreeResource is built from the game's bytes and the definitions and served through kiln.assets as an
//    override; the original loader then builds every map from it. A build is reused while a world holds a tree (all
//    worlds of the process must agree on the index order); changes wait for the next world.
//  - LoginCheck detour: before the game checks a joining player's UnlockedSkillNodes (initialized == 0), ids the tree
//    does not know are removed (the game would reset the whole tree). Records go to a ring; Pre resolves the entity.
//  - kiln#236: edits of the game's own nodes ("gameTree": {"edits": [...]}, define's "edits") are built into the same copy (a node
//    moved, re-linked, re-costed, given levels, another effect, or hidden). When they can make a saved tree invalid, the login
//    guard then repairs the joining character's list by the game's own join-check rules (save_repair.h) instead of letting the
//    game reset the whole tree.
//  - Every game call and memory read is SEH-guarded; a fault turns that part off (logged).
#include "../owner_retire.h"
#include "kiln_mod_files.hpp"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "game_functions/skills.g.h"
#include "../assets/kiln_assets_internal.h"
#include "kiln_api.h"
#include "kiln_boot_collector.hpp"
#include "kiln_game_enum.hpp"
#include "kiln_skills.h"
#include "kiln_hook.hpp"
#include "services/kiln_assets.h"
#include "services/kiln_profile.h"
#include "services/kiln_world.h"
#include "shadow.h"
#include "canvas.h"
#include "client_view.h"
#include "file_conditions.h"
#include "page_overflow.h"
#include "purchase_burst.h"
#include "look.h"
#include "game_request.h"
#include "login_diagnostic.h"
#include "save_repair.h"
#include "tree.h"
#include "strip_ring.h"
#include "trim_afford.h"

namespace fs = std::filesystem;
using namespace kiln::skills;

namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnAssetsApi* A = nullptr;
const KilnWorldApi* W = nullptr;
const KilnPlayersApi* P = nullptr;

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[1400];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}
#define SI(...) logf(KILN_LOG_INFO, "skills: " __VA_ARGS__)
#define SW(...) logf(KILN_LOG_WARN, "skills: " __VA_ARGS__)

KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }
KilnStr kstr(const std::string& s) { return KilnStr{s.data(), s.size()}; }

std::wstring widen(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}
std::string narrow(const std::wstring& w) {
    if (w.empty()) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}
std::string api_path(int kind) {
    char b[1024];
    size_t n = 0;
    if (g_api->path(kind, b, sizeof b, &n) != KILN_OK) return {};
    return std::string(b, n);
}

// ------------------------------------------------------------------------------------------------ the game ------
bool g_node_by_id_ok = false;

struct Layout {
    int64_t data = 0x20, guid = 0x38, node_map = 0x48, link_map = 0xa0, index_map = 0xf8, ids = 0x150, roots = 0x178;
    int64_t login_tree = 0xd0, login_unlocked = 0x80, login_ui = 0x20;
} L;

// HashMap (the engine's): bits +0x08, capacity +0x10, keys +0x28, values +0x40, count +0x54 from the map.
constexpr int64_t kMapCap = 0x10, kMapCount = 0x54;
// UnlockedSkillNodes (2316 B): initialized +0, knownSkillNodes[256] +4, activeSkillImpacts[256] +0x404,
// unlockLevel[256] +0x804, version +0x904, changeCount +0x908. PlayerSkillsUi (136 B): masks[4] +0, levels[100] +0x20.
constexpr size_t kUnlocked = 2316, kUi = 136, kU_Ids = 4, kU_Levels = 0x804, kU_Change = 0x908, kUi_Levels = 0x20;

std::atomic<bool> g_load_on{false}, g_guard_on{false}, g_fns_on{false};
std::string g_reason;
std::mutex g_reason_mu;
void set_reason(const char* fmt, ...) {
    char b[160];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::lock_guard lock(g_reason_mu);
    if (g_reason.empty()) g_reason = b;
}

// ---- SEH-guarded helpers (no C++ objects with destructors in these) ----
bool g_read(const void* src, void* dst, size_t n) {
    if (!src) return false;
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T>
bool rd(uintptr_t a, T* out) {
    return g_read(reinterpret_cast<const void*>(a), out, sizeof(T));
}
// node pointer or null; *fault on an exception
uint8_t* g_node(uint32_t id, void* tree, bool* fault) {
    const auto r = gf::skills::nodeById::call(g_owner, id, tree);
    if (!r.ok()) {
        *fault = true;
        return nullptr;
    }
    return static_cast<uint8_t*>(r.value);
}
int64_t g_spent(const void* masks, const void* levels, void* tree) {
    const auto r = gf::skills::pointsSpent::call(g_owner, const_cast<void*>(masks), const_cast<void*>(levels), tree);
    return r.ok() ? r.value : -1;
}

// ------------------------------------------------------------------------------------------------ texts ---------
using SetTextsFn = void (*)(uint32_t tag, const char* json, size_t len);
SetTextsFn g_set_texts = nullptr;

// ------------------------------------------------------------------------------------------------ definitions ---
std::mutex g_mu;  // definitions, the build, the live trees
std::vector<std::unique_ptr<Def>> g_defs;
std::vector<std::unique_ptr<LinkDef>> g_links;  // dev.32 G6b: links between nodes the tree has (the skills registry's), by owner
std::vector<std::unique_ptr<EditDef>> g_edits;  // kiln#236: edits of the game's own nodes, by owner
size_t g_edit_seq = 0;                          // definition order of edits (the order one mod's apply in)
// kiln#283: the SKILLS page's spec labels the mods define (skills/*.json "gameTree": {"labels"}, define's "labels"); client look only
struct LabelEntry {
    look::LabelDef def;
    KilnOwner owner = 0;
    bool code = false;  // define's: the owner's next "labels" replace them
};
std::vector<LabelEntry> g_labels;
uint64_t g_label_seq = 0;
// kiln#236: the native nodes of the tree Kiln serves, for the login guard's repair (null: the tree has no edit that needs it)
std::mutex g_repair_mu;
std::shared_ptr<const repair::Graph> g_repair;
std::vector<uint8_t> g_vanilla;     // the game's resource as first read (before Kiln's override)
std::vector<uint8_t> g_built;       // what Kiln serves now (empty: nothing served)
Built g_last;                       // the last build's numbers
uint8_t g_key_guid[16] = {};
uint8_t g_vanilla_guid[16] = {};  // the GUID g_vanilla was read by (kiln#236 review: a handshake may read it before a world does)
bool g_have_key = false, g_served = false, g_dirty = true;
uint64_t g_builds = 0, g_worlds = 0;
// A boot generation's required participants (prepare): their nodes the first tree build leaves out stop the start (kiln.boot
// activation_fault), reported from hk_tree_load with no lock held.
kiln::boot::LateFaults g_late;
struct LateFault {
    std::string mod, key, why;
};
std::vector<LateFault> g_late_pending;  // g_mu
struct LiveTree {
    uintptr_t tree;
    uint32_t kind;  // KILN_WORLD_*, 99 = not known
};
std::vector<LiveTree> g_live;
std::map<std::string, KilnOwner> g_mod_owner;  // boot owners by mod dir / cache id

const char* state_name(int s) {
    switch (s) {
    case kInTree: return "in-tree";
    case kError: return "error";
    case kOrphaned: return "orphaned";
    case kPending: return "pending";
    default: return "defined";
    }
}

std::string manifest_id(const fs::path& dir, std::string* version = nullptr) {
    std::ifstream f(dir / L"kiln.mod.json", std::ios::binary);
    if (!f) return {};
    std::string s((std::istreambuf_iterator<char>(f)), {});
    json j = json::parse(s, nullptr, false, true);
    if (version) *version = j.is_object() && j.contains("version") && j["version"].is_string() ? j["version"].get<std::string>() : std::string();
    return j.is_object() && j.contains("id") && j["id"].is_string() ? j["id"].get<std::string>() : std::string();
}

// Both PNGs use the same owner and base directory but separate cache keys.
void icon_from_file(KilnOwner owner, NodeIcon& icon, const uint8_t seed[16], bool inactive, const fs::path& base) {
    if (icon.file.empty() || !A) return;
    fs::path p = widen(icon.file);
    if (p.is_relative()) p = base / p;
    uint8_t g[16];
    icon_guid(seed, g, inactive);
    const std::string ps = narrow(p.wstring());
    if (A->icon_register_file(owner, g, kstr(ps)) != KILN_OK) return;
    std::memcpy(icon.guid, g, 16);
    icon.registered = true;
    icon.ready = false;  // guard_icons checks again just before building the tree
}

// Adds (or replaces) one definition; caller holds g_mu. Returns the state text for the report.
std::string add_def(std::unique_ptr<Def> nd, std::string* error) {
    for (auto& d : g_defs) {
        if (std::memcmp(d->node.guid, nd->node.guid, 16) != 0) continue;
        if (d->owner == nd->owner || d->state == kOrphaned || d->source.rfind("cache:", 0) == 0 ||
            (!nd->owner_id.empty() && d->owner_id == nd->owner_id)) {
            d = std::move(nd);
            g_dirty = true;
            return "redefined";
        }
        *error = "GUID " + guid_str(nd->node.guid) + " is defined by " + (d->owner_id.empty() ? d->source : d->owner_id);
        return "error";
    }
    g_defs.push_back(std::move(nd));
    g_dirty = true;
    return "defined";
}

// raw JSON of code definitions per mod (for the boot cache)
std::map<std::string, std::map<std::string, json>> g_code_json;  // mod -> guid -> node JSON
std::map<std::string, std::map<std::string, json>> g_code_edits;  // kiln#236: mod -> "0x<node>" -> edit JSON
// kiln#236 review: the cache is the code's of this run. A mod's first code definition in a process starts its cache again (what an
// earlier run cached and this one's code no longer defines goes), and the cache names the mod's version: a cache of another version
// is not read (an update that moved code edits into its files, or dropped them, never meets an old cache).
std::set<std::string> g_code_fresh;                 // mods whose cache this process started again
std::map<std::string, std::string> g_mod_version;   // mod id -> kiln.mod.json "version" (the load order's)

void save_cache(const std::string& mod) {
    if (mod.empty()) return;
    const std::string dir = api_path(KILN_PATH_DATA) + "\\skills\\defined";
    std::error_code ec;
    fs::create_directories(widen(dir), ec);
    json arr = json::array(), earr = json::array();
    for (auto& [g, j] : g_code_json[mod]) arr.push_back(j);
    for (auto& [n, j] : g_code_edits[mod]) earr.push_back(j);
    const fs::path f = fs::path(widen(dir)) / widen(mod + ".json");
    const fs::path tmp = f.wstring() + L".tmp";
    {
        std::ofstream o(tmp, std::ios::binary | std::ios::trunc);
        if (!o) return;
        json doc = {{"format", 1}, {"mod", mod}, {"nodes", arr}};
        if (!earr.empty()) doc["edits"] = earr;
        if (auto v = g_mod_version.find(mod); v != g_mod_version.end() && !v->second.empty()) doc["version"] = v->second;
        const std::string s = doc.dump(1);
        o.write(s.data(), static_cast<std::streamsize>(s.size()));
    }
    fs::rename(tmp, f, ec);
}

int load_nodes(KilnOwner owner, const std::string& owner_id, const std::string& source, const json& nodes,
               const fs::path& base, json* report) {
    int n = 0;
    for (const json& e : nodes) {
        auto d = std::make_unique<Def>();
        std::string why;
        json r = json::object();
        if (!parse_node(e, &d->node, &why)) {
            r["state"] = "error";
            r["error"] = why;
            if (e.is_object() && e.contains("guid")) r["guid"] = e["guid"];
            SW("%s: a node definition is refused: %s", source.c_str(), why.c_str());
        } else {
            d->owner = owner;
            d->owner_id = owner_id;
            d->source = source;
            icon_from_file(owner, d->node.icon, d->node.guid, false, base);
            icon_from_file(owner, d->node.icon_inactive, d->node.guid, true, base);
            r["guid"] = guid_str(d->node.guid);
            r["id"] = hex32(d->node.id);
            r["name"] = d->node.name;
            std::string err;
            const std::string st = add_def(std::move(d), &err);
            r["state"] = st;
            if (!err.empty()) r["error"] = err;
            if (st != "error") ++n;
        }
        if (report) report->push_back(r);
    }
    return n;
}

// kiln#236: the icon GUID of a mod's edit of a game node: one per node and mod, so two mods' PNGs of one node never share a key
// (the one whose edit wins is drawn, whichever registered last)
void edit_icons_from_files(KilnOwner owner, EditDef& e, const fs::path& base) {
    if (e.icon.file.empty() && e.icon_inactive.file.empty()) return;
    uint8_t g[16];
    edit_guid(e.node, g);
    const uint32_t h = fnv1a(e.owner_id.data(), e.owner_id.size());
    for (int i = 0; i < 4; ++i) g[i] ^= static_cast<uint8_t>(h >> (8 * i));
    icon_from_file(owner, e.icon, g, false, base);
    icon_from_file(owner, e.icon_inactive, g, true, base);
}

bool code_source(const std::string& source) { return source == "code" || source.rfind("cache:", 0) == 0; }

// kiln#236: edits of game nodes; caller holds g_mu. A code edit replaces the same mod's earlier code (or cached) edit of that node;
// a file's edits stay as the files have them. A node the mod's own files (or boot definitions) edit is theirs: a code edit of it is
// refused, as a dedicated server leaves its cached code edit out (it reads its files first), so client and server build one tree.
int load_edits(KilnOwner owner, const std::string& owner_id, const std::string& source, const json& edits, const fs::path& base,
               json* report) {
    int n = 0;
    for (const json& e : edits) {
        auto d = std::make_unique<EditDef>();
        std::string why;
        json r = json::object();
        if (e.is_object() && e.contains("node")) r["node"] = e["node"];
        const bool parsed = parse_edit(e, d.get(), &why);
        bool filed = false;
        if (parsed && code_source(source) && !owner_id.empty())
            for (auto& x : g_edits) filed |= x->node == d->node && x->owner_id == owner_id && x->state != kOrphaned && !code_source(x->source);
        if (filed) {
            why = "the mod's own skills/*.json (or boot definitions) edit node " + hex32(d->node) +
                  ": a code edit of it is left out (one mod edits a node in one place; a dedicated server reads its files before the cache "
                  "of code edits)";
            r["state"] = "error";
            r["error"] = why;
            SW("%s (mod %s): %s", source.c_str(), owner_id.c_str(), why.c_str());
        } else if (!parsed) {
            r["state"] = "error";
            r["error"] = why;
            SW("%s: an edit of a game node is refused: %s", source.c_str(), why.c_str());
        } else {
            d->owner = owner, d->owner_id = owner_id, d->source = source, d->seq = ++g_edit_seq;
            edit_icons_from_files(owner, *d, base);
            r["node"] = hex32(d->node);
            bool replaced = false;
            if (code_source(source))
                for (auto& x : g_edits)
                    if (x->node == d->node && x->state != kOrphaned && code_source(x->source) &&
                        (x->owner == owner || (!owner_id.empty() && x->owner_id == owner_id))) {
                        x = std::move(d);
                        replaced = true;
                        break;
                    }
            if (!replaced) g_edits.push_back(std::move(d));
            g_dirty = true;
            r["state"] = replaced ? "redefined" : "defined";
            ++n;
        }
        if (report) report->push_back(r);
    }
    return n;
}

// kiln#283: labels of the SKILLS page; caller holds g_mu. Their texts go to the game's loca like nodes' (kc_nc_set_texts).
int load_labels(KilnOwner owner, const std::string& owner_id, const std::string& source, bool code, const json& labels, json* report) {
    int n = 0;
    for (const json& e : labels) {
        LabelEntry x;
        std::string why;
        json r = json::object();
        if (e.is_object() && e.contains("label")) r["label"] = e["label"];
        if (!look::parse_label(e, &x.def, &why)) {
            r["state"] = "error";
            r["error"] = why;
            SW("%s: a label of the SKILLS page is refused: %s", source.c_str(), why.c_str());
        } else {
            x.def.owner_id = owner_id, x.def.source = source, x.def.seq = ++g_label_seq;
            x.owner = owner, x.code = code;
            // the GUID its own text is drawn under (deterministic: the same mod and name give the same one on every client). A
            // define without a mod id (a native caller that names none) keys it by its owner, so two such callers' labels of one
            // name stay two labels with two texts
            const std::string key_mod = owner_id.empty() ? "owner:" + std::to_string(owner) : owner_id;
            look::label_guid(key_mod, x.def.game ? hex32(x.def.target_tag) : x.def.name, x.def.guid);
            if (!x.def.game) r["name"] = x.def.name;
            r["tag"] = hex32(look::fnv1a32(x.def.guid, 16));
            r["state"] = "defined";
            g_labels.push_back(std::move(x));
            ++n;
        }
        if (report) report->push_back(r);
    }
    return n;
}

// The labels to the page (apply order: mod id, then definition order) and their texts to the game's loca. Caller holds g_mu.
void push_labels_locked() {
    std::vector<const LabelEntry*> order;
    for (const LabelEntry& x : g_labels) order.push_back(&x);
    std::stable_sort(order.begin(), order.end(), [](const LabelEntry* a, const LabelEntry* b) {
        return a->def.owner_id != b->def.owner_id ? a->def.owner_id < b->def.owner_id : a->def.seq < b->def.seq;
    });
    std::vector<look::LabelDef> defs;
    for (const LabelEntry* x : order) {
        defs.push_back(x->def);
        if (g_set_texts && !x->def.text.is_null()) {
            // {"*": .., "en": ..}: kc_nc_set_texts reads an object by language (a bare string is its text for every language)
            const std::string js = (x->def.text.is_string() ? json{{"*", x->def.text}} : x->def.text).dump();
            g_set_texts(look::fnv1a32(x->def.guid, 16), js.data(), js.size());
        }
    }
    look::set_labels(std::move(defs));
}

// kiln#283: every node's colour on the SKILLS page: its definition's, a game node's from its edits (the last mod's), and a
// section entry's for its section. From the tree just built (`b`; caller holds g_mu).
void push_colors_locked(const Built& b) {
    std::vector<std::pair<uint32_t, look::NodeColor>> own;
    std::vector<std::pair<uint32_t, look::Paint>> incoming;
    std::vector<uint32_t> entries;
    std::set<uint32_t> kiln_ids;
    std::string why;
    for (auto& d : g_defs) {
        if (d->state != kInTree) continue;
        kiln_ids.insert(d->node.id);
        look::NodeColor c;
        const bool has = !d->node.color.is_null() && look::parse_node_color(d->node.color, &c, &why);
        if (has) own.emplace_back(d->node.id, c);
        look::Paint link;
        if (look::parse_paint(d->node.link_color, &link)) incoming.emplace_back(d->node.id, link);
        // a section's start: an entry, or a mod's root (kiln#355)
        if ((d->node.entry || d->node.type == kRoot) && (has || link.set)) entries.push_back(d->node.id);
    }
    std::vector<const EditDef*> es;
    for (auto& e : g_edits)
        if (e->state == kInTree && (!e->color.is_null() || !e->link_color.is_null())) es.push_back(e.get());
    std::stable_sort(es.begin(), es.end(), [](const EditDef* a, const EditDef* b) {
        return a->owner_id != b->owner_id ? a->owner_id < b->owner_id : a->seq < b->seq;
    });
    for (const EditDef* e : es) {
        look::NodeColor c;
        if (!e->color.is_null() && look::parse_node_color(e->color, &c, &why)) own.emplace_back(e->node, c);
        look::Paint link;
        if (look::parse_paint(e->link_color, &link)) incoming.emplace_back(e->node, link);
    }
    std::unordered_map<uint32_t, std::vector<uint32_t>> links;
    if (!entries.empty()) {
        const std::vector<uint8_t>& t = b.bytes.empty() ? g_vanilla : b.bytes;
        for (RepairNode& n : native_graph(t.data(), t.size())) links[n.id] = std::move(n.links);
        // both ways: a mod's root keeps its own lists empty (kiln#355), so its links are only in its neighbours' lists
        std::vector<std::pair<uint32_t, uint32_t>> back;
        for (const auto& [id, ends] : links)
            for (uint32_t o : ends) back.emplace_back(o, id);
        for (const auto& [o, id] : back) {
            auto& l = links[o];
            if (std::find(l.begin(), l.end(), id) == l.end()) l.push_back(id);
        }
    }
    auto colors = look::node_colors(own, entries, kiln_ids, links);
    auto link_colors = look::node_colors(incoming, entries, kiln_ids, links);
    if (!colors.empty()) SI("%zu node(s) of the SKILLS page have a colour of their own or their section's", colors.size());
    if (!link_colors.empty()) SI("%zu node(s) of the SKILLS page have an incoming link colour of their own or their section's", link_colors.size());
    look::set_colors(std::move(colors), std::move(link_colors));
}

// kiln#393: publishes file/boot/code-defined node -> pool assignments into shadow.cpp. Caller holds g_mu.
void push_pools_locked() {
    std::unordered_map<uint32_t, std::string> pools;
    for (auto& d : g_defs) {
        if (d->state == kOrphaned || d->node.pool.empty()) continue;
        pools[d->node.id] = d->node.pool;
    }
    std::vector<const EditDef*> es;
    for (auto& e : g_edits)
        if (e->state != kOrphaned && e->has_pool) es.push_back(e.get());
    std::stable_sort(es.begin(), es.end(), [](const EditDef* a, const EditDef* b) {
        return a->owner_id != b->owner_id ? a->owner_id < b->owner_id : a->seq < b->seq;
    });
    for (const EditDef* e : es) {
        if (e->pool.empty()) pools.erase(e->node);
        else pools[e->node] = e->pool;
    }
    shadow::set_tree_pools(std::move(pools));
}

// `boot`: a boot generation's prepare. A required participant (kiln_boot_collector.hpp, entry_error) is refused for a file that
// cannot be read or is not JSON and for a node that is refused; another mod's are logged and skipped as they always were.
void load_file(KilnOwner owner, const std::string& owner_id, const fs::path& file, const fs::path& base,
               const std::vector<conditions::ModRecord>& known_mods, const kiln::boot::Input* boot = nullptr) {
    const std::string key = "skills/" + narrow(file.filename().wstring());
    const std::string mod_label = owner_id.empty() ? narrow(base.filename().wstring()) : owner_id;
    const auto strict = [&](const std::string& why) { kiln::boot::entry_error(boot, owner_id, "skills", key, "kiln.skills: " + key + ": " + why); };
    std::ifstream f(file, std::ios::binary);
    if (!f) {
        SW("%s cannot be read (skipped)", narrow(file.wstring()).c_str());
        strict("cannot be read");
        return;
    }
    std::string s((std::istreambuf_iterator<char>(f)), {});
    json j = json::parse(s, nullptr, false, true);
    const std::string src = narrow(file.wstring());
    if (j.is_discarded() || !j.is_object()) {
        SW("%s is not a JSON object (skipped)", src.c_str());
        strict("not a JSON object");
        return;
    }
    // kiln#389: per-file "when" / "unless" conditions evaluated against every mod Kiln knows for this process.
    const conditions::Result cond = conditions::evaluate(j, known_mods, g_api->side() == KILN_SIDE_SERVER);
    if (!cond.valid) {
        SW("mod %s: skipped %s (invalid condition: %s)", mod_label.c_str(), key.c_str(), cond.summary.c_str());
        strict("invalid condition: " + cond.summary);
        return;
    }
    if (!cond.matched) {
        SI("mod %s: skipped %s (%s)", mod_label.c_str(), key.c_str(), cond.summary.c_str());
        return;
    }
    if (!j.contains("gameTree")) return;  // Kiln trees only (Kiln.Skills reads those)
    const json& gt = j["gameTree"];
    const json nodes = gt.is_object() && gt.contains("nodes") ? gt["nodes"] : gt.is_array() ? gt : json::array();
    const json edits = gt.is_object() && gt.contains("edits") ? gt["edits"] : json::array();
    const json labels = gt.is_object() && gt.contains("labels") ? gt["labels"] : json::array();  // kiln#283
    if (!nodes.is_array() || !edits.is_array() || !labels.is_array()) {
        SW("%s: \"gameTree\" must be {\"nodes\": [...], \"edits\": [...], \"labels\": [...]}", src.c_str());
        strict("\"gameTree\" must be {\"nodes\": [...], \"edits\": [...], \"labels\": [...]}");
        return;
    }
    std::lock_guard lock(g_mu);
    json report = json::array();
    const int n = load_nodes(owner, owner_id, src, nodes, base, boot ? &report : nullptr);
    int ne = 0;
    if (!edits.empty()) {
        json erep = json::array();
        ne = load_edits(owner, owner_id, src, edits, base, &erep);
        for (size_t i = 0; i < erep.size(); ++i)
            if (erep[i].value("state", std::string()) == "error")
                strict("gameTree.edits[" + std::to_string(i) + "]: " + erep[i].value("error", std::string("refused")));
    }
    int nl = 0;
    if (!labels.empty()) {  // kiln#283
        json lrep = json::array();
        nl = load_labels(owner, owner_id, src, false, labels, &lrep);
        for (size_t i = 0; i < lrep.size(); ++i)
            if (lrep[i].value("state", std::string()) == "error")
                strict("gameTree.labels[" + std::to_string(i) + "]: " + lrep[i].value("error", std::string("refused")));
        push_labels_locked();
    }
    SI("mod %s: using %s (%d node(s), %d edit(s), %d label(s)%s)", mod_label.c_str(), key.c_str(), n, ne, nl,
       cond.had_conditions ? ("; conditions met: " + cond.summary).c_str() : "");
    for (size_t i = 0; i < report.size(); ++i)
        if (report[i].value("state", std::string()) == "error")
            strict("gameTree.nodes[" + std::to_string(i) + "]" + (report[i].contains("guid") && report[i]["guid"].is_string() ? " (" + report[i]["guid"].get<std::string>() + ")" : std::string()) +
                   ": " + report[i].value("error", std::string("refused")));
}

// The game-tree definitions of the load order: the mods' skills/*.json, then (a boot generation, chapter 08) what their OnBoot staged,
// then the code definitions cached by earlier runs; a node an earlier source defined stays the earlier source's. `boot`: the generation's
// prepare input (a mod it excludes is left out whole); `made`: every owner created here.
void load_boot_definitions(const kiln::boot::Input* boot = nullptr, std::vector<KilnOwner>* made = nullptr) {
    const KilnProfileApi* prof = static_cast<const KilnProfileApi*>(g_api->service(KilnStr{"kiln.profile", 12}, 1));
    std::vector<conditions::ModRecord> known_mods;
    if (prof && prof->header.size >= sizeof(KilnProfileApi) && prof->known_mods) {
        const KilnStr km = prof->known_mods();
        if (km.ptr && km.len) known_mods = conditions::parse_known_mods(std::string_view(km.ptr, km.len));
    }
    std::set<std::string> mod_ids;
    auto one = [&](const std::string& dir) {
        const fs::path d = widen(dir);
        std::string version;
        const std::string id = manifest_id(d, &version);
        if (!id.empty()) g_mod_version[id] = version;
        if (boot && !id.empty() && boot->out(id)) {
            SI("mod %s is out of the boot generation: its skills are not read", id.c_str());
            return;
        }
        if (!id.empty()) mod_ids.insert(id);
        std::error_code ec;
        if (!fs::is_directory(d / L"skills", ec)) return;
        std::vector<fs::path> files;
        for (auto it = fs::directory_iterator(d / L"skills", ec); !ec && it != fs::directory_iterator(); it.increment(ec))
            if (it->is_regular_file(ec) && it->path().extension() == L".json") files.push_back(it->path());
        std::sort(files.begin(), files.end());
        if (files.empty()) return;
        KilnOwner o = g_api->owner_create(kstr("skills:" + (id.empty() ? dir : id)));
        if (made) made->push_back(o);
        g_mod_owner[id.empty() ? dir : id] = o;
        for (auto& f : files) load_file(o, id, f, d, known_mods, boot);
    };
    std::vector<std::string> content_dirs;
    if (kiln::mod_files::read_strings(g_api, content_dirs)) {
        for (const auto& dir : content_dirs) one(dir);
    } else {
        bool scan_dropins = true;
        if (prof && prof->header.size >= KILN_PROFILE_API_V1_SIZE) {
            const uint32_t n = prof->count(KILN_PROFILE_KIND_KILN);
            for (uint32_t i = 0; i < n; ++i) {
                KilnProfileMod m{sizeof m};
                if (prof->get(KILN_PROFILE_KIND_KILN, i, &m) == KILN_OK && m.enabled) one(std::string(m.path.ptr, m.path.len));
            }
            const bool used = prof->mode() == KILN_PROFILE_ACTIVE || prof->mode() == KILN_PROFILE_ONCE;
            if (used) scan_dropins = (prof->dropins() & (1u << KILN_PROFILE_KIND_KILN)) != 0;
        }
        if (scan_dropins) {
            const std::string mods = api_path(KILN_PATH_MODS);
            std::error_code ec;
            std::vector<fs::path> dirs;
            for (auto it = fs::directory_iterator(widen(mods), ec); !ec && it != fs::directory_iterator(); it.increment(ec))
                if (it->is_directory(ec) && !fs::exists(it->path() / L".disabled", ec)) dirs.push_back(it->path());
            std::sort(dirs.begin(), dirs.end());
            for (auto& d : dirs) one(narrow(d.wstring()));
        }
    }
    // a boot generation's documents ({"nodes": [...]}, the cache's form), each mod's after its files
    if (boot)
        for (const std::string& mod : mod_ids) {
            for (const auto& b : boot->docs("skills", mod)) {
                if (!b.document.is_object() || ((!b.document.contains("nodes") || !b.document["nodes"].is_array()) &&
                                                (!b.document.contains("edits") || !b.document["edits"].is_array()) &&
                                                (!b.document.contains("labels") || !b.document["labels"].is_array())))
                    throw kiln::boot::Refusal(mod, "skills", b.key,
                                              "kiln.skills: a boot document is not {\"nodes\": [...], \"edits\": [...], \"labels\": [...]}");
                std::lock_guard lock(g_mu);
                KilnOwner o = g_mod_owner.count(mod) ? g_mod_owner[mod] : g_api->owner_create(kstr("skills:" + mod));
                if (!g_mod_owner.count(mod) && made) made->push_back(o);
                g_mod_owner[mod] = o;
                int n_nodes = 0, n_edits = 0, n_labels = 0;
                size_t at = 0;
                if (b.document.contains("edits") && b.document["edits"].is_array()) {
                    json filtered = json::array();
                    for (const json& e : b.document["edits"]) {
                        // File-wins precedence: if a skills/*.json file of this mod already edited this node, keep the file's edit.
                        EditDef probe;
                        std::string why;
                        bool file_has = false;
                        if (parse_edit(e, &probe, &why)) {
                            for (const auto& x : g_edits)
                                if (x->node == probe.node && x->owner_id == mod && x->state != kOrphaned &&
                                    !code_source(x->source) && x->source.rfind("boot:", 0) != 0)
                                    file_has = true;
                        }
                        if (!file_has) filtered.push_back(e);
                    }
                    if (!filtered.empty()) {
                        json erep = json::array();
                        n_edits = load_edits(o, mod, "boot:" + mod + "/" + b.key, filtered, fs::path(widen(api_path(KILN_PATH_KILN))), &erep);
                        for (size_t i = 0; i < erep.size(); ++i)
                            if (erep[i].value("state", std::string()) == "error")
                                kiln::boot::entry_error(boot, mod, "skills", b.key, "kiln.skills: edits[" + std::to_string(i) + "]: " + erep[i].value("error", std::string("refused")));
                    }
                }
                if (b.document.contains("labels") && b.document["labels"].is_array()) {  // kiln#283
                    json lrep = json::array();
                    n_labels = load_labels(o, mod, "boot:" + mod + "/" + b.key, false, b.document["labels"], &lrep);
                    for (size_t i = 0; i < lrep.size(); ++i)
                        if (lrep[i].value("state", std::string()) == "error")
                            kiln::boot::entry_error(boot, mod, "skills", b.key, "kiln.skills: labels[" + std::to_string(i) + "]: " + lrep[i].value("error", std::string("refused")));
                    push_labels_locked();
                }
                for (const json& e : b.document.contains("nodes") && b.document["nodes"].is_array() ? b.document["nodes"] : json::array()) {
                    const std::string where = "nodes[" + std::to_string(at++) + "]";
                    uint8_t g[16];
                    if (!e.is_object() || !e.contains("guid") || !e["guid"].is_string() || !guid_parse(e["guid"].get<std::string>(), g)) {
                        SW("boot definition %s of mod %s: %s has no GUID (skipped)", b.key.c_str(), mod.c_str(), where.c_str());
                        kiln::boot::entry_error(boot, mod, "skills", b.key, "kiln.skills: " + where + ": no \"guid\"");
                        continue;
                    }
                    bool have = false;
                    for (auto& d : g_defs) have |= std::memcmp(d->node.guid, g, 16) == 0;
                    if (have) continue;  // its data file defines it: the file wins
                    json report = json::array();
                    n_nodes += load_nodes(o, mod, "boot:" + mod + "/" + b.key, json::array({e}), fs::path(widen(api_path(KILN_PATH_KILN))), &report);
                    if (!report.empty() && report[0].value("state", std::string()) == "error")
                        kiln::boot::entry_error(boot, mod, "skills", b.key, "kiln.skills: " + where + ": " + report[0].value("error", std::string("refused")));
                }
                if (n_nodes || n_edits || n_labels)
                    SI("mod %s: using boot:%s (%d node(s), %d edit(s), %d label(s))", mod.c_str(), b.key.c_str(), n_nodes, n_edits, n_labels);
            }
        }
    // code definitions cached by earlier runs, for mods that are in the load order now
    const fs::path cache = fs::path(widen(api_path(KILN_PATH_DATA))) / L"skills" / L"defined";
    std::error_code ec;
    for (auto it = fs::directory_iterator(cache, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        if (!it->is_regular_file(ec) || it->path().extension() != L".json") continue;
        const std::string mod = narrow(it->path().stem().wstring());
        if (!mod_ids.count(mod)) {
            SI("cached code definitions of mod %s are not used: the mod is not in the load order", mod.c_str());
            continue;
        }
        std::ifstream f(it->path(), std::ios::binary);
        std::string s((std::istreambuf_iterator<char>(f)), {});
        json j = json::parse(s, nullptr, false, true);
        if (!j.is_object() || !j.contains("nodes") || !j["nodes"].is_array()) continue;
        if (const auto v = g_mod_version.find(mod); j.contains("version") && j["version"].is_string() && v != g_mod_version.end() &&
                                                    !v->second.empty() && j["version"].get<std::string>() != v->second) {
            SI("cached code definitions of mod %s are of its version %s, not %s: not used (its code defines them again; on a dedicated "
               "server they are in from the next start)", mod.c_str(), j["version"].get<std::string>().c_str(), v->second.c_str());
            continue;
        }
        std::lock_guard lock(g_mu);
        if (j.contains("edits") && j["edits"].is_array()) {  // kiln#236: as for nodes, a node the mod's own files edit stays theirs
            KilnOwner eo = g_mod_owner.count(mod) ? g_mod_owner[mod] : g_api->owner_create(kstr("skills:" + mod));
            if (!g_mod_owner.count(mod) && made) made->push_back(eo);
            g_mod_owner[mod] = eo;
            json keep = json::array();
            for (const json& e : j["edits"]) {
                EditDef probe;
                std::string why;
                if (!parse_edit(e, &probe, &why)) continue;
                bool filed = false;
                for (auto& x : g_edits) filed |= x->node == probe.node && x->owner_id == mod && x->state != kOrphaned && !code_source(x->source);
                if (filed) continue;
                g_code_edits[mod][hex32(probe.node)] = e;
                keep.push_back(e);
            }
            const int ne = load_edits(eo, mod, "cache:" + mod, keep, fs::path(widen(api_path(KILN_PATH_KILN))), nullptr);
            if (ne) SI("%d edit(s) of game nodes of mod %s from its cached code definitions", ne, mod.c_str());
        }
        KilnOwner o = g_mod_owner.count(mod) ? g_mod_owner[mod] : g_api->owner_create(kstr("skills:" + mod));
        if (!g_mod_owner.count(mod) && made) made->push_back(o);
        g_mod_owner[mod] = o;
        int n = 0;
        for (const json& e : j["nodes"]) {
            uint8_t g[16];
            if (!e.is_object() || !e.contains("guid") || !e["guid"].is_string() || !guid_parse(e["guid"].get<std::string>(), g))
                continue;
            bool have = false;
            for (auto& d : g_defs) have |= std::memcmp(d->node.guid, g, 16) == 0;
            if (have) continue;
            g_code_json[mod][guid_str(g)] = e;
            n += load_nodes(o, mod, "cache:" + mod, json::array({e}), fs::path(widen(api_path(KILN_PATH_KILN))), nullptr);
        }
        if (n) SI("%d game-tree node(s) of mod %s from its cached code definitions", n, mod.c_str());
    }
}

// ------------------------------------------------------------------------------------------------ building ------
std::vector<std::pair<uint32_t, json>> g_last_edit_texts;  // kiln#236: Built::edit_texts of the tree served (g_mu)

void register_texts(tooltip::Descriptions& descriptions) {
    if (!g_set_texts) return;
    for (auto& d : g_defs) {
        if (d->state != kInTree || !d->node.texts.is_object()) continue;
        const auto tags = tooltip::publish(*d, [](uint32_t tag, const json& per) {
            const std::string js = per.dump();
            g_set_texts(tag, js.data(), js.size());
        });
        if (tags[1]) descriptions.emplace(d->node.id, tags);
    }
    // kiln#236: the texts edits give game nodes (the last mod's, by id), under the node's edit tags
    for (const auto& [node, texts] : g_last_edit_texts) {
        uint8_t g[16];
        edit_guid(node, g);
        static const char* const kSlots[3] = {"name", "description", "perLevel"};
        for (int s = 0; s < 3; ++s) {
            json per = json::object();
            for (auto& [lang, t] : texts.items())
                if (t.is_object() && t.contains(kSlots[s]) && t[kSlots[s]].is_string()) per[lang] = t[kSlots[s]];
            if (per.empty()) continue;
            const std::string js = per.dump();
            g_set_texts(text_tag(g, s), js.data(), js.size());
        }
    }
}

// Icons the UI cache does not serve (yet) would stop the game's UI ("corrupted game ui texture"): such a node draws
// its like node's icon instead.
void guard_icons(const std::vector<Def*>& defs, const std::vector<EditDef*>& edits) {
    if (!A) return;
    auto guard = [](NodeIcon& icon) {
        if (icon.registered || icon.ready) icon.check_cache(A->icon_state(icon.guid));
    };
    for (auto* d : defs) guard(d->node.icon), guard(d->node.icon_inactive);
    for (auto* e : edits) guard(e->icon), guard(e->icon_inactive);
}

// kiln.assets' calls for Kiln's own services (composed_by, serves); null: none here.
const KilnAssetsInternalApi* assets_internal() {
    static const KilnAssetsInternalApi* const table = [] {
        const auto* x = static_cast<const KilnAssetsInternalApi*>(g_api->service(kstr(KILN_ASSETS_INTERNAL_SERVICE), KILN_ASSETS_INTERNAL_VERSION));
        return x && x->header.size >= offsetof(KilnAssetsInternalApi, serves) + sizeof(void*) && x->composed_by && x->serves ? x : nullptr;
    }();
    return table;
}

// The mods whose nodes, links and edits are in the tree just built, for kiln.assets' lines about it. g_mu held.
void name_tree_mods(const KilnAssetKey& key) {
    const KilnAssetsInternalApi* X = assets_internal();
    if (!X) return;
    std::set<std::string> mods;
    for (const auto& d : g_defs)
        if (d->state == kInTree) mods.insert(d->owner_id);
    for (const auto& l : g_links)
        if (l->state == kInTree) mods.insert(l->owner_id);
    for (const auto& e : g_edits)
        if (e->state == kInTree) mods.insert(e->owner_id);
    std::string all;
    for (const std::string& m : mods)
        if (!m.empty()) all += (all.empty() ? "" : ", ") + m;
    X->composed_by(&key, kstr(all), KILN_ASSETS_AGAIN_NEXT_WORLD);
}

// Builds and serves (caller holds g_mu). Only while no world holds a tree, or for the first build.
void rebuild_locked(const char* why) {
    std::vector<Def*> ds;
    for (auto& d : g_defs) ds.push_back(d.get());
    std::vector<LinkDef*> ls;
    for (auto& l : g_links) ls.push_back(l.get());
    std::vector<EditDef*> es;
    for (auto& e : g_edits) es.push_back(e.get());
    guard_icons(ds, es);
    const uint32_t need = g_api->side() == KILN_SIDE_CLIENT ? 2u : 1u;  // a client also needs the screen part
    // Shadow nodes only once their hooks are in: prepare_tree arms them before the build (set_tree below keeps or drops
    // them), so a hook that does not install leaves this build without shadow nodes instead of serving a tree whose
    // nodes past the game's caps nothing answers for.
    const bool shadow_on = ds.empty() ? shadow::level() >= need : shadow::prepare_tree();
    Built b = build(g_vanilla.data(), g_vanilla.size(), ds, false, g_set_texts != nullptr, shadow_on, &ls, &es);
    ++g_builds;
    g_dirty = false;
    for (const auto& p : b.problems) SW("%s", p.c_str());
    for (auto& l : g_links)
        if (l->state == kError) SW("the link %s -> %s of %s is not in the tree: %s", l->from.c_str(), l->to.c_str(), l->owner_id.c_str(), l->error.c_str());
    for (auto& d : g_defs)
        if (d->state == kError) SW("node %s (%s, %s) is not in the tree: %s", d->node.name.c_str(), guid_str(d->node.guid).c_str(),
                                   d->source.c_str(), d->error.c_str());
    for (auto& e : g_edits) {
        if (e->state == kError) SW("the edit of game node %s (%s, %s) is not in the tree: %s", hex32(e->node).c_str(), e->owner_id.c_str(),
                                   e->source.c_str(), e->error.c_str());
        for (const auto& n : e->notes) SW("the edit of game node %s (%s): %s", hex32(e->node).c_str(), e->owner_id.c_str(), n.c_str());
    }
    const auto late = [] {  // a required boot mod's own node (not Kiln's cache of its code) that is not in the tree
        for (auto& d : g_defs)
            if (d->state == kError && d->source.rfind("cache:", 0) != 0 && g_late.take(d->owner_id))
                g_late_pending.push_back({d->owner_id, d->node.name, "node " + d->node.name + " (" + guid_str(d->node.guid) + ", " +
                                                                         d->source + ") is not in the tree: " + d->error});
    };
    struct Late {
        decltype(late)& f;
        ~Late() { f(); }  // after the resource is served or refused below
    } late_at_end{late};
    KilnAssetKey key{};
    std::memcpy(key.guid, g_key_guid, 16);
    key.type = 0xe4b6994fu;  // keen::SkillTreeResource
    tooltip::Descriptions descriptions;
    if (b.added_nodes == 0 && b.added_links == 0 && b.edited.empty()) {
        if (g_served && A) A->resource_remove(g_owner, &key);
        g_served = false;
        g_built.clear();
    } else {
        name_tree_mods(key);
        const KilnResult r = A ? A->resource_put(g_owner, &key, b.bytes.data(), b.bytes.size(), KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT)
                               : KILN_ERR_UNAVAILABLE;
        if (r != KILN_OK) {
            SW("kiln.assets refused the expanded skill tree (%d): the game's tree stays as it is", r);
            for (auto& d : g_defs)
                if (d->state == kInTree) d->state = kError, d->error = "kiln.assets refused the expanded resource";
            for (auto& e : g_edits)
                if (e->state == kInTree) e->state = kError, e->error = "kiln.assets refused the expanded resource";
            g_served = false;
            g_built.clear();
        } else {
            g_served = true;
            g_built = b.bytes;
            g_last_edit_texts = b.edit_texts;
            register_texts(descriptions);
        }
    }
    if (g_api->side() == KILN_SIDE_CLIENT) push_colors_locked(b);  // kiln#283: the page's node and link colours (look only)
    push_pools_locked();  // kiln#393: node -> named pool assignments from skills/*.json and edits
    if (g_api->side() == KILN_SIDE_CLIENT) {
        if (!descriptions.empty()) SI("%zu node(s) of the SKILLS page have level-scaled descriptions", descriptions.size());
        look::set_descriptions(std::move(descriptions));
    }
    const uint32_t roots = b.roots();  // kiln#355: the page's 32-root note (before b.graph moves)
    {
        // kiln#236: the login guard repairs every joining character's list against the tree the worlds load, edits or not: a save made
        // under edits that are gone (a mod removed: its maxLevel, links or hidden nodes) is repaired back to the game's tree, not reset
        std::vector<RepairNode> graph = g_served ? std::move(b.graph) : native_graph(g_vanilla.data(), g_vanilla.size());
        shadow::set_tree(g_served ? b.shadow : std::vector<ShadowNode>{}, graph);
        std::lock_guard lock(g_repair_mu);
        g_repair = graph.empty() ? nullptr : std::make_shared<const repair::Graph>(repair::make_graph(std::move(graph)));
    }
    if (!b.edited.empty())
        SI("%s: %u game node(s) edited by mods (%u hidden, %u game link(s) taken away)%s", why, b.edited_nodes, b.hidden_nodes,
           b.removed_links, g_served && b.repair ? "; the login guard repairs saved trees by the game's own rules" : "");
    SI("%s: skill tree built: %u nodes (%u game + %u Kiln, %u of them shadow nodes), %u links "
       "(%u + %u), %u of 256 native node slots and %u of 100 level slots free, %zu bytes%s",
       why, b.nodes, b.vanilla_nodes, b.added_nodes, b.shadow_nodes, b.links, b.vanilla_links, b.added_links,
       b.free_native_slots(), b.free_levels, b.bytes.size(),
       g_served ? " (served as the game's resource)" : " (the game's own)");
    // kiln#395: a tree another mod made bigger than the game's 256 nodes. Kiln's copy keeps the game's nodes byte for byte
    // (tests/tree_edit_test.cpp). A note for reading logs, not a warning, and once, not again for every world that changes Kiln's nodes
    static uint32_t noted = 0;
    if (g_served && g_api->side() == KILN_SIDE_CLIENT && b.vanilla_nodes > repair::kMaskBits && noted != b.vanilla_nodes) {
        noted = b.vanilla_nodes;
        SI("another mod made the game's skill tree bigger (%u nodes); Kiln keeps all of them and adds its mods' nodes", b.vanilla_nodes);
    }
    if (g_served) canvas::warn_if_overfull(b.nodes, roots);
    g_last = std::move(b);
    g_last.bytes.clear();
    g_last.graph.clear();
}

uint32_t kind_of_tree(uintptr_t tree) {
    for (uint32_t k : {KILN_WORLD_SERVER, KILN_WORLD_CLIENT}) {
        const uintptr_t w = g_api->world(k);
        if (w && g_api->singleton(w, kstr("g38_skilltree::SkillTree")) == tree) return k;
    }
    // before a world's first step the core does not know it yet: a dedicated server has only its server world
    return g_api->side() == KILN_SIDE_SERVER ? KILN_WORLD_SERVER : 99;
}

// The whole tree is the game's (g_mu held): every required boot mod with a node of its own is reported.
void late_whole(const std::string& why) {
    for (auto& d : g_defs)
        if (d->source.rfind("cache:", 0) != 0 && g_late.take(d->owner_id)) g_late_pending.push_back({d->owner_id, "", why});
}

// No lock held: what the tree build left out of a required boot mod stops the start (the call does not return then).
void report_late() {
    std::vector<LateFault> faults;
    {
        std::lock_guard lock(g_mu);
        faults.swap(g_late_pending);
    }
    for (const LateFault& f : faults)
        kiln::boot::activation_fault(g_api, g_owner, f.mod, "skills", f.key,
                                     "kiln.skills, while a world loaded its skill tree (the stop comes at world load): " + f.why);
}

std::mutex g_prepare_mu;
std::recursive_mutex g_prepare_call;  // explicit replacement drains the previous call, retirement never does
KilnOwner g_prepare_owner = 0;
void(KILN_CALL* g_prepare_cb)(void*) = nullptr;
void* g_prepare_user = nullptr;
std::atomic<bool> g_prepared{false};

// Runs the host's pre-tree-build prepare callback once after g_vanilla is readable (outside g_mu so mods can call
// base_tree, define/edit, and set labels safely). Idempotent across before_load and t_resource(0/3).
void run_prepare_once() {
    if (g_prepared.load(std::memory_order_acquire)) return;
    std::lock_guard call(g_prepare_call);
    decltype(g_prepare_cb) cb;
    void* user;
    KilnOwner owner;
    {
        std::lock_guard lock(g_prepare_mu);
        if (g_prepared.load(std::memory_order_relaxed) || !g_prepare_cb) return;
        owner = g_prepare_owner;
        cb = g_prepare_cb;
        user = g_prepare_user;
        g_prepare_cb = nullptr;
        g_prepare_user = nullptr;
        g_prepared.store(true, std::memory_order_release);
    }
    if (kiln::retire::gone(owner)) return;
    try {
        cb(user);
    } catch (...) {
        SW("pre-world game-tree prepare callback threw an exception");
    }
}

bool read_vanilla_locked();

// Kiln's nodes are in a copy of the tree that may be served no more: the mod whose whole tree it was made from was removed or
// reloaded (kiln.assets dropped Kiln's copy with it), or a mod put its whole tree after it. Then they go into the tree that is
// served now, when the next world loads. Not while a world holds a tree: Kiln's answers are about that one. g_mu held.
void follow_tree_locked() {
    if (!g_served || !g_live.empty() || !A) return;
    const KilnAssetsInternalApi* X = assets_internal();
    KilnAssetKey key{};
    std::memcpy(key.guid, g_key_guid, 16);
    key.type = 0xe4b6994fu;
    if (!X || X->serves(g_owner, &key)) return;
    A->resource_remove(g_owner, &key);
    g_served = false;
    g_dirty = true;
    g_built.clear();
    std::vector<uint8_t> was;
    was.swap(g_vanilla);
    if (!read_vanilla_locked()) g_vanilla = std::move(was);  // before_load reads it again and says when it cannot
    for (auto& d : g_defs)
        if (d->state == kInTree) d->state = kPending;
    for (auto& e : g_edits)
        if (e->state == kInTree) e->state = kPending;
    SI("a mod's whole skill tree was put, reloaded or removed after Kiln added its mods' nodes: they go into the tree served now when "
       "the next world loads");
}

// Runs before the game's loader when the tree's data is 0. Never throws.
void before_load(void* T) {
    try {
        uint8_t guid[16];
        if (!g_read(static_cast<uint8_t*>(T) + L.guid, guid, 16)) return;
        {
            std::lock_guard lock(g_mu);
            if (!g_have_key) {
                std::memcpy(g_key_guid, guid, 16);
                g_have_key = true;
            } else if (std::memcmp(g_key_guid, guid, 16) != 0) {
                SW("a skill tree reads resource %s, not %s: left alone", guid_str(guid).c_str(), guid_str(g_key_guid).c_str());
                return;
            }
            // the live trees of worlds that are gone (a missed stop) do not hold the build back
            g_live.erase(std::remove_if(g_live.begin(), g_live.end(), [](const LiveTree& t) {
                             return t.kind != 99 && g_api->world(t.kind) == 0;
                         }), g_live.end());
            follow_tree_locked();
            // Read again here before a build while nothing of Kiln's is served: kiln.assets puts a build above the mod's whole
            // copy it was made from only when the putting thread read that copy (an early read is another thread's, or another
            // GUID's).
            if (!g_served && (g_builds == 0 || g_dirty)) g_vanilla.clear();
            if (g_vanilla.empty()) {
                KilnAssetKey key{};
                std::memcpy(key.guid, guid, 16);
                key.type = 0xe4b6994fu;
                size_t n = 0;
                KilnResult r = A ? A->resource_read(&key, nullptr, 0, &n) : KILN_ERR_UNAVAILABLE;
                if ((r == KILN_OK || r == KILN_ERR_BUFFER_TOO_SMALL) && n > 16 && n < (64u << 20)) {
                    g_vanilla.resize(n);
                    r = A->resource_read(&key, g_vanilla.data(), n, &n);
                    std::memcpy(g_vanilla_guid, guid, 16);
                }
                if (r != KILN_OK) {
                    g_vanilla.clear();
                    SW("the game's SkillTreeResource %s did not read (%d): the tree stays the game's", guid_str(guid).c_str(), r);
                    late_whole("the game's skill tree resource did not read (" + std::to_string(r) + "): no Kiln node is in the tree");
                    return;
                }
                const json s = summary(g_vanilla.data(), g_vanilla.size());
                SI("the game's skill tree %s: %s nodes, %s links, levelIndex up to %s (%zu bytes)", guid_str(guid).c_str(),
                   s.value("nodes", json(0)).dump().c_str(), s.value("links", json(0)).dump().c_str(),
                   s.value("levelMax", json(0)).dump().c_str(), g_vanilla.size());
            }
        }
        // kiln#389: let mods inspect the base tree (as ShroudForge/other loaders left it) and submit code positions/labels
        // before the first world's tree is built (g_mu released so callbacks can call base_tree and define/edit).
        run_prepare_once();
        std::lock_guard lock(g_mu);
        // the live trees of worlds that are gone (a missed stop) do not hold the build back
        g_live.erase(std::remove_if(g_live.begin(), g_live.end(), [](const LiveTree& t) {
                         return t.kind != 99 && g_api->world(t.kind) == 0;
                     }), g_live.end());
        if (g_builds == 0 || (g_dirty && g_live.empty())) {
            rebuild_locked(g_builds == 0 ? "first world" : "next world");
        } else if (g_dirty) {
            for (auto& d : g_defs)
                if (d->state == kDefined) d->state = kPending;
            for (auto& e : g_edits)  // kiln#236
                if (e->state == kDefined) e->state = kPending;
            SI("a world loads its skill tree while another holds the current one: it gets the same tree (%u nodes); "
               "changed definitions wait for the next world",
               g_last.nodes);
        }
        g_live.push_back({reinterpret_cast<uintptr_t>(T), kind_of_tree(reinterpret_cast<uintptr_t>(T))});
        ++g_worlds;
    } catch (...) {
        SW("building the skill tree failed (exception): the tree stays the game's");
        try {
            std::lock_guard lock(g_mu);
            late_whole("building the skill tree failed: no Kiln node is in the tree");
        } catch (...) {
        }
    }
}

void after_load(void* T) {
    const uintptr_t t = reinterpret_cast<uintptr_t>(T);
    uint64_t data = 0, ids = 0;
    uint32_t nmap = 0, lmap = 0, imap = 0;
    uint64_t ncap = 0, lcap = 0, icap = 0, idcap = 0;
    if (!rd(t + L.data, &data) || !data) return;  // not loaded yet (the resource system answers later)
    rd(t + L.ids + 8, &ids);
    rd(t + L.ids + 16, &idcap);
    rd(t + L.node_map + kMapCount, &nmap);
    rd(t + L.link_map + kMapCount, &lmap);
    rd(t + L.index_map + kMapCount, &imap);
    rd(t + L.node_map + kMapCap, &ncap);
    rd(t + L.link_map + kMapCap, &lcap);
    rd(t + L.index_map + kMapCap, &icap);
    uint32_t want_n, want_l;
    bool served;
    {
        std::lock_guard lock(g_mu);
        want_n = g_last.nodes;
        want_l = g_last.links;
        served = g_served;
    }
    const uint32_t k = kind_of_tree(t);
    const bool ok = ids == want_n && nmap == want_n && imap == want_n && lmap == want_l;
    logf(ok ? KILN_LOG_INFO : KILN_LOG_WARN,
         "skills: the %s world's skill tree loaded %llu nodes and %u links (expected %u / %u%s): node map %u of %llu, "
         "link map %u of %llu, index map %u of %llu, id list %llu of %llu%s",
         k == KILN_WORLD_SERVER ? "server" : k == KILN_WORLD_CLIENT ? "client" : "new", static_cast<unsigned long long>(ids),
         lmap, want_n, want_l, served ? ", Kiln's resource" : ", the game's resource", nmap,
         static_cast<unsigned long long>(ncap), lmap, static_cast<unsigned long long>(lcap), imap,
         static_cast<unsigned long long>(icap), static_cast<unsigned long long>(ids), static_cast<unsigned long long>(idcap),
         ok ? "" : " - MISMATCH");
}

struct TreeLoadFrame {
    void* tree = nullptr;
    bool loading = false;
};
struct TreeLoadStack {
    static constexpr size_t kCap = 8;
    TreeLoadFrame frames[kCap]{};
    size_t depth = 0;
};
struct LoginCheckFrame {
    void* out = nullptr;
    void* iter = nullptr;
};
struct LoginCheckStack {
    static constexpr size_t kCap = 8;
    LoginCheckFrame frames[kCap]{};
    size_t depth = 0;
};
thread_local TreeLoadStack t_tree_load;
thread_local LoginCheckStack t_login_check;

void on_tree_load_before(gf::skills::treeLoad::BeforeEvent& ev) {
    uint64_t data = 1;
    const bool loading = ev.tree && g_load_on.load(std::memory_order_relaxed) &&
                         rd(reinterpret_cast<uintptr_t>(ev.tree) + L.data, &data) && data == 0;
    if (!loading || t_tree_load.depth >= TreeLoadStack::kCap) return;
    t_tree_load.frames[t_tree_load.depth++] = TreeLoadFrame{ev.tree, true};
    before_load(ev.tree);
    report_late();  // before the game reads the tree
}

void on_tree_load_after(gf::skills::treeLoad::AfterEvent& ev) {
    if (t_tree_load.depth == 0) return;
    const TreeLoadFrame& top = t_tree_load.frames[t_tree_load.depth - 1];
    if (top.tree != ev.tree) return;
    const bool loading = top.loading;
    --t_tree_load.depth;
    if (!ev.cancelled() && loading) after_load(ev.tree);
}

// ---- login guard ----
std::mutex g_strip_mu;
StripRing g_strips;
struct StripPending {
    uint64_t seq;
    uintptr_t comp;
    bool repair = false;  // kiln#236: the repair of a saved tree for the edited tree (not unknown ids)
    bool trimmed = false;  // levels given back from a tree over its points (trim_afford.h)
    std::string copy = {};  // trimmed: where the tree as it was is written (keep_copy)
};
std::vector<StripPending> g_strip_pending;
std::vector<uintptr_t> g_reset_notice_pending;  // over-budget login resets when shadow::owner_of was idle
std::vector<std::pair<uintptr_t, int>> g_trim_notice_pending;  // the same for trees that only gave levels back (list, levels)
std::mutex g_trim_mu;
trim::Sessions g_trim;  // trees over their points, while their levels are given back one by one (g_trim_mu)
std::atomic<uint64_t> g_stripped{0};
std::atomic<uint64_t> g_step{0};

// SEH part: finds ids the tree does not know; strips them (after asking the game for write access). Returns count.
// Shadow nodes found in the list (they never belong there) are moved out too: *n_shadow of them, in sids / slevels.
int strip_raw(uint8_t* iter, uint32_t* ids, uint8_t* levels, uintptr_t* comp, uint32_t* sids, uint8_t* slevels,
              int* n_shadow) {
    __try {
        uint8_t* u = *reinterpret_cast<uint8_t**>(iter + L.login_unlocked);
        void* tree = *reinterpret_cast<void**>(iter + L.login_tree);
        if (!u || !tree || u[0] != 0) return 0;
        int slots[256];
        int n = 0, ns = 0;
        for (int i = 0; i < 256; ++i) {
            uint32_t id;
            std::memcpy(&id, u + kU_Ids + i * 4, 4);
            if (!id) continue;
            if (shadow::is_shadow(id)) {
                if (ns < 256) sids[ns] = id, slevels[ns] = u[kU_Levels + i], ++ns;
                slots[n++] = i;
            } else {
                const auto nr = gf::skills::nodeById::call(g_owner, id, tree);
                if (!nr.ok()) return -2;
                if (!nr.value) slots[n++] = i;
            }
        }
        *n_shadow = ns;
        if (!n) return 0;
        const auto wr = gf::skills::writeAccess::call(g_owner, iter + L.login_unlocked);
        if (!wr.ok()) return -2;
        uint8_t* w = static_cast<uint8_t*>(wr.value);
        if (w != u) return -1;
        for (int k = 0; k < n; ++k) {
            const int i = slots[k];
            if (k < 16) {
                std::memcpy(&ids[k], u + kU_Ids + i * 4, 4);
                levels[k] = u[kU_Levels + i];
            }
            std::memset(u + kU_Ids + i * 4, 0, 4);
            u[kU_Levels + i] = 0;
        }
        *comp = reinterpret_cast<uintptr_t>(u);
        return n;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -2;
    }
}

// kiln#236, SEH part: a copy of the list the game's join check judges (still `initialized` 0). False when it can't be read.
bool read_list(uint8_t* iter, uint32_t* ids, uint8_t* levels, uint8_t** list) {
    __try {
        uint8_t* u = *reinterpret_cast<uint8_t**>(iter + L.login_unlocked);
        if (!u || u[0] != 0) return false;
        std::memcpy(ids, u + kU_Ids, 256 * 4);
        std::memcpy(levels, u + kU_Levels, 256);
        *list = u;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// kiln#236, SEH part: writes a repair (after asking the game for write access, as the strip does): slots cleared, level bytes set.
int write_repair(uint8_t* iter, uint8_t* u, const int* strip, int ns, const int* lslots, const uint8_t* lbytes, int nl) {
    __try {
        const auto wr = gf::skills::writeAccess::call(g_owner, iter + L.login_unlocked);
        if (!wr.ok()) return -2;
        if (static_cast<uint8_t*>(wr.value) != u) return -1;
        for (int k = 0; k < ns; ++k) {
            std::memset(u + kU_Ids + strip[k] * 4, 0, 4);
            u[kU_Levels + strip[k]] = 0;
        }
        for (int k = 0; k < nl; ++k) u[kU_Levels + lslots[k]] = lbytes[k];
        return ns + nl;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -2;
    }
}

// Writes a repair plan into the list and records it, so GameNodesRefundedEvent and the kiln.log line of the next tick come out
// (on_pre). Returns write_repair's result: below 0, nothing was written.
int apply_plan(uint8_t* iter, uint8_t* u, const repair::Plan& plan, const uint32_t* ids, const uint8_t* levels) {
    int strip[256], lslots[256];
    uint8_t lbytes[256];
    const int ns = static_cast<int>(std::min<size_t>(plan.strip.size(), 256)), nl = static_cast<int>(std::min<size_t>(plan.levels.size(), 256));
    for (int k = 0; k < ns; ++k) strip[k] = plan.strip[k];
    for (int k = 0; k < nl; ++k) lslots[k] = plan.levels[k].first, lbytes[k] = plan.levels[k].second;
    const int r = write_repair(iter, u, strip, ns, lslots, lbytes, nl);
    if (r < 0) return r;
    g_stripped.fetch_add(static_cast<uint64_t>(ns));
    std::lock_guard lock(g_strip_mu);
    KilnSkillsStrip& s = g_strips.add(g_step.load());
    for (int k = 0; k < ns && s.count < 16; ++k, ++s.count) s.ids[s.count] = ids[strip[k]], s.levels[s.count] = levels[strip[k]];
    for (int k = 0; k < nl && s.count < 16; ++k, ++s.count)
        s.ids[s.count] = ids[lslots[k]], s.levels[s.count] = static_cast<uint8_t>(((levels[lslots[k]] >> 5) - (lbytes[k] >> 5)) << 5);
    g_strip_pending.push_back({s.seq, reinterpret_cast<uintptr_t>(u), true});
    return r;
}

// kiln#236: mods edited the tree (hidden nodes, links taken away, maxLevel or a root's type changed): the joining character's list is
// made to pass the game's own join check (save_repair.h) instead of the game resetting the whole tree. Only what the check would
// reject changes: a level above its node's maxLevel is cut to it, an unlocked node no root reaches any more is taken out. Points are
// derived, never stored, so theirs are free again. Recorded like the strip (GameNodesRefundedEvent: a cut level is its node with
// the levels taken back). kiln#395: a node that may hang on a game node past position 255 stays (save_repair.h, plan_combined); if
// the check then says "not linked", rescue_list takes it out.
void repair_list(uint8_t* iter, const repair::Graph& graph) {
    uint32_t ids[256];
    uint8_t levels[256];
    uint8_t* u = nullptr;
    if (!read_list(iter, ids, levels, &u)) return;
    repair::Plan plan;
    if (!shadow::repair_plan_for(u, ids, levels, 256, &plan)) plan = repair::plan(graph, ids, levels, 256);
    static std::atomic<bool> said{false};
    if (graph.unseen && !said.load(std::memory_order_relaxed)) {
        repair::Plan listed;  // what would go if only the list counted
        if (!shadow::repair_plan_for(u, ids, levels, 256, &listed, false)) listed = repair::plan(graph, ids, levels, 256, false);
        if (listed.strip.size() > plan.strip.size() && !said.exchange(true))
            SI("a joining character has %zu learned node(s) that no known path links to a root, but game nodes past position 255 may: which "
               "of those are learned only the mod that added them knows, so Kiln leaves them to the join check, and takes them out "
               "if it says they are not linked (said once)",
               listed.strip.size() - plan.strip.size());
    }
    if (plan.empty()) return;
    if (const int r = apply_plan(iter, u, plan, ids, levels); r < 0)
        SW("the login guard could not repair a character's tree for the edited skill tree (%d): the game's own check judges it", r);
}

// kiln#395: the join check said "not linked to a root" of the list the repair passed, and the game would reset the whole tree. What
// the list shows cut off (or else the game's own walk) is taken out instead (save_repair.h, rescue_plan), and the check is asked
// again. True: at least one node is out of the list, so the answer can become "not ready yet". False: nothing was written.
bool rescue_list(uint8_t* iter) {
    if (!g_guard_on.load(std::memory_order_relaxed)) return false;
    std::shared_ptr<const repair::Graph> graph;
    {
        std::lock_guard lock(g_repair_mu);
        graph = g_repair;
    }
    uint32_t ids[256];
    uint8_t levels[256];
    uint8_t* u = nullptr;
    if (!graph || !read_list(iter, ids, levels, &u)) return false;
    repair::Plan listed;  // what the list says alone
    if (!shadow::repair_plan_for(u, ids, levels, 256, &listed, false)) listed = repair::plan(*graph, ids, levels, 256, false);
    const repair::Plan plan = repair::rescue_plan(*graph, std::move(listed), ids, levels, 256);
    if (plan.strip.empty()) return false;
    {
        static repair::RescueRounds rounds;
        std::lock_guard lock(g_strip_mu);
        if (!rounds.next(reinterpret_cast<uintptr_t>(u), GetTickCount64())) {
            SW("unlinked node(s) taken out of a joining character's tree come back before every check (another mod?): the check's answer stands");
            return false;
        }
    }
    if (const int r = apply_plan(iter, u, plan, ids, levels); r < 0) {
        SW("the login guard could not take the unlinked node(s) out of a character's tree (%d): the check's answer stands", r);
        return false;
    }
    SI("the game's join check says %zu learned node(s) of a joining character are not linked to a root, so they are taken out and "
       "the check is asked again",
       plan.strip.size());
    return true;
}

// A rejection is only the verdict. The caller or Reset may be patched by another loader; the reset hook observes
// actual clearing separately, so this diagnostic never claims that the tree was reset.
bool foreign_login_reset_call() {
    const auto* hooks = kiln::hooks_v2(g_api);
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) || !hooks->code_state) return false;
    uintptr_t call = 0;
    if (g_api->symbol(kstr("skills/LoginResetCall"), &call) != KILN_OK || !call) return false;
    uint32_t state = KILN_CODE_UNKNOWN; uint64_t generation = 0;
    // Include the call's argument setup: keep-skills patches jump from there over the call, leaving its E8 untouched.
    int64_t span = 0;
    if (g_api->constant(kstr("skills/login.reset_span"), &span) != KILN_OK || span <= 0 || span > KILN_HOOKS_CODE_RANGE_MAX) return false;
    return hooks->code_state(call, static_cast<size_t>(span), &state, &generation) == KILN_OK && state == KILN_CODE_FOREIGN;
}

// Kept out of handle_failed_check so clang-cl /EHa never mixes C++ EH destructors with __try/__except in one frame.
void enqueue_reset_notice(const void* u) {
    std::lock_guard lock(g_strip_mu);
    if (g_reset_notice_pending.size() < 64) g_reset_notice_pending.push_back(reinterpret_cast<uintptr_t>(u));
}

const uint8_t* login_list(uint8_t* iter);
// ---- a tree over its points (trim_afford.h): a level comes off instead of the game's reset of the whole tree ----
// SEH part: asks the game for write access to the list, as the strip and the repair do.
bool take_write(uint8_t* iter, const uint8_t* u) {
    __try {
        const auto wr = gf::skills::writeAccess::call(g_owner, iter + L.login_unlocked);
        return wr.ok() && static_cast<const uint8_t*>(wr.value) == u;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// SEH part: the list's ids and level bytes, as read_list read them.
bool put_list(uint8_t* u, const trim::List& l) {
    __try {
        std::memcpy(u + kU_Ids, l.ids, sizeof l.ids);
        std::memcpy(u + kU_Levels, l.levels, sizeof l.levels);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// SEH part: the list as it is, whether or not the game counts it `initialized` yet.
bool get_list(const uint8_t* u, trim::List& l) {
    __try {
        std::memcpy(l.ids, u + kU_Ids, sizeof l.ids);
        std::memcpy(l.levels, u + kU_Levels, sizeof l.levels);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// The game's own sum of spent points for the list as it is written now, as its join check counts it.
std::optional<int> spent_now(uint8_t* ui, uint8_t* u, void* tree) {
    const auto rebuilt = gf::skills::uiRebuild::call(g_owner, ui, u, tree);
    if (!rebuilt.ok() || !rebuilt.value) return std::nullopt;
    const auto spent = gf::skills::pointsSpent::call(g_owner, ui, ui + kUi_Levels, tree);
    if (!spent.ok()) return std::nullopt;
    return spent.value;
}

// The copy, before anything of a tree is given back: a file under Kiln's data folder (its path is returned), and kiln.log.
// Whose tree it is, kiln.log says once the player is in the world (on_pre).
std::string keep_copy(const trim::List& l) {
    const std::string text = trim::copy_text(l);
    std::string path = "not written";
    try {
        if (const std::string data = api_path(KILN_PATH_DATA); !data.empty()) {
            static std::atomic<uint32_t> count{0};
            SYSTEMTIME t{};
            GetLocalTime(&t);
            char name[64];
            std::snprintf(name, sizeof name, "%04u%02u%02u-%02u%02u%02u-%u.txt", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond,
                          ++count);
            const fs::path dir = fs::path(widen(data)) / L"kiln.skills" / L"trees";
            fs::create_directories(dir);
            std::ofstream out(dir / name, std::ios::binary);
            out << "# A character's skill tree that cost more than its skill points, as it was before (node id, level)\n" << text;
            out.flush();
            if (out) path = data + "\\kiln.skills\\trees\\" + name;
        }
    } catch (...) {
    }
    SI("a joining character's skill tree costs more than its skill points. The tree as it was (node id, level; the copy: %s):",
       path.c_str());
    std::string line;
    int n = 0;
    for (size_t at = 0, end; at < text.size(); at = end + 1) {
        end = text.find('\n', at);
        line += (line.empty() ? "" : ", ") + text.substr(at, end - at);
        if (++n % 20 == 0 || end + 1 >= text.size()) {
            SI("  %s", line.c_str());
            line.clear();
        }
    }
    return path;
}

// The join check says no for the points alone. True: the list is one level shorter and the check is to be asked again (it judges,
// every step, until it passes). False: the list is as it was, and the game's answer stands.
bool trim_one(uint8_t* iter, uint8_t* u, void* tree, uint8_t* ui) {
    if (!g_guard_on.load(std::memory_order_relaxed) || shadow::client_list(u)) return false;
    std::shared_ptr<const repair::Graph> graph;
    {
        std::lock_guard lock(g_repair_mu);
        graph = g_repair;
    }
    trim::List now;
    uint8_t* list = nullptr;
    if (!graph || !read_list(iter, now.ids, now.levels, &list) || list != u) return false;
    const auto at = reinterpret_cast<uintptr_t>(u);
    std::lock_guard lock(g_trim_mu);
    bool fresh = false;
    trim::Session& session = g_trim.open(at, now, &fresh);
    if (fresh) session.copy = keep_copy(now);
    if (session.rounds >= trim::kMaxRounds || !take_write(iter, u)) {
        g_trim.drop(at);
        return false;
    }
    // Kiln nodes that already hang on nothing are not this step's doing
    const auto loose_before = shadow::loose_shadow(u, now.ids, now.levels, trim::kSlots);
    const auto newly_loose = [&](const trim::List& after) {
        auto loose = shadow::loose_shadow(u, after.ids, after.levels, trim::kSlots);
        std::erase_if(loose, [&](const auto& n) { return std::find(loose_before.begin(), loose_before.end(), n) != loose_before.end(); });
        return loose;
    };
    const auto loose = [&](const trim::List& after) {
        repair::Plan plan;
        if (!shadow::repair_plan_for(u, after.ids, after.levels, trim::kSlots, &plan))
            plan = repair::plan(*graph, after.ids, after.levels, trim::kSlots);
        return trim::Loose{std::move(plan.strip), static_cast<int>(newly_loose(after).size())};
    };
    // the game's sum is read from the list itself: each list asked about is written and counted, then the step taken is what stays
    const auto step = trim::next_step(*graph, now, loose, [&](const trim::List& trial) -> std::optional<int> {
        return put_list(u, trial) ? spent_now(ui, u, tree) : std::nullopt;
    });
    if (step) session.take(*step);
    const bool written = put_list(u, step ? session.after : now);
    gf::skills::uiRebuild::call(g_owner, ui, u, tree);
    if (step && written) {
        if (step->remove)
            if (const auto went = newly_loose(session.after); !went.empty()) {
                shadow::drop_loose_shadow(u, went);
                session.kiln.insert(session.kiln.end(), went.begin(), went.end());
            }
        return true;
    }
    g_trim.drop(at);
    return false;
}

// The check passed a list: what the rounds before gave back is recorded (GameNodesRefundedEvent) and the player is told.
void trim_passed(uint8_t* iter) {
    std::optional<trim::Session> done;
    const uint8_t* u = login_list(iter);
    {
        std::lock_guard lock(g_trim_mu);
        trim::List now;
        if (g_trim.empty() || !u || !get_list(u, now)) return;
        done = g_trim.close(reinterpret_cast<uintptr_t>(u), now);
    }
    if (!done) return;
    const auto given = done->given();
    const int levels = done->levels_given();
    g_stripped.fetch_add(given.size());
    const bool told = shadow::record_login_trim_notice(u, levels);
    std::lock_guard lock(g_strip_mu);
    if (!told && g_trim_notice_pending.size() < 64) g_trim_notice_pending.emplace_back(reinterpret_cast<uintptr_t>(u), levels);
    for (size_t first = 0; first < given.size(); first += 16) {
        KilnSkillsStrip& s = g_strips.add(g_step.load());
        for (size_t k = first; k < given.size() && s.count < 16; ++k, ++s.count)
            s.ids[s.count] = given[k].first, s.levels[s.count] = given[k].second;
        g_strip_pending.push_back({s.seq, reinterpret_cast<uintptr_t>(u), false, true, done->copy});
    }
}

// The check judged and said no: kiln.log says why. kiln#395: a "not linked to a root" is answered by rescue_list first, and then
// becomes the game's own "not ready yet" (as on_login_before answers its waits): the caller keeps `initialized` 0, resets nothing
// and asks again next step, with every mod's hook in the check.
void handle_failed_check(uint8_t* out, uint8_t* iter) {
    uint8_t* u = nullptr;
    void* tree = nullptr;
    uint8_t* ui = nullptr;
    uint32_t count = 0;
    __try {
        if (out[0] != 0 || out[8] != 0) return;
        u = *reinterpret_cast<uint8_t**>(iter + L.login_unlocked);
        tree = *reinterpret_cast<void**>(iter + L.login_tree);
        ui = *reinterpret_cast<uint8_t**>(iter + L.login_ui);
        if (!u || !tree || !ui) return;
        for (int i = 0; i < 256; ++i) {
            uint32_t id;
            std::memcpy(&id, u + kU_Ids + i * 4, 4);
            if (id) ++count;
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return;
    }
    if (!g_fns_on) {
        SW("the game's join check rejected a character's tree (%u nodes); %s", count, diagnostic::rejection_suffix(foreign_login_reset_call()));
        return;
    }
    const auto r_reb = gf::skills::uiRebuild::call(g_owner, ui, u, tree);
    const bool rebuilt = r_reb.ok() && r_reb.value;
    const auto r_con = rebuilt ? gf::skills::treeConnected::call(g_owner, ui, tree) : gf::CallResult<bool>{};
    const bool connected = r_con.ok() && r_con.value;
    // another loader's reset call: a "no" costs nothing there, so the list is left alone
    const bool foreign = foreign_login_reset_call();
    if (rebuilt && r_con.ok() && !r_con.value && !foreign && rescue_list(iter)) {
        out[0] = 1;
        std::memset(out + 4, 0, 4);
        out[8] = 0;
        return;
    }
    const auto r_lvl = rebuilt ? gf::skills::levelsValid::call(g_owner, u, ui, tree) : gf::CallResult<bool>{};
    const bool levels = r_lvl.ok() && r_lvl.value;
    // kiln#393: if the tree failed ONLY on points over budget (crash between unlock and save, missing/old skillPoolPaid,
    // or character arriving from another server with the same pool mod), backfill unlocked pool-assigned nodes into
    // PoolLedger and ask the join check again instead of resetting the tree.
    if (rebuilt && connected && levels && !foreign && shadow::backfill_missing_pools(u, tree)) {
        out[0] = 1;
        std::memset(out + 4, 0, 4);
        out[8] = 0;
        return;
    }
    // over the points alone (a mod that made skills cheaper is gone, a cost was raised): a level at a time, not the whole tree
    if (rebuilt && connected && levels && !foreign && trim_one(iter, u, tree, ui)) {
        out[0] = 1;
        std::memset(out + 4, 0, 4);
        out[8] = 0;
        return;
    }
    if (rebuilt && connected && levels && !foreign && !shadow::record_login_reset_notice(u))
        enqueue_reset_notice(u);
    SW("the game's join check rejected a character's tree (%u nodes): %s; %s", count,
       !rebuilt ? "a node id the tree does not know" : !connected ? "some nodes are not linked to a root (an admin force unlock?)"
       : !levels ? "a level above a node's maxLevel" : "it costs more than the character's skill points",
       diagnostic::rejection_suffix(foreign));
}

// SEH part: the list the game's join check judges (its first byte, `initialized`, is still 0 when the check runs).
const uint8_t* login_list(uint8_t* iter) {
    __try {
        return *reinterpret_cast<uint8_t**>(iter + L.login_unlocked);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

void on_login_before(gf::skills::loginCheck::BeforeEvent& ev) {
    auto* iter = static_cast<uint8_t*>(ev.iter);
    // PlayerRules.SkillCost (review 31.33): a player's join check waits until Kiln.Rules has given their paid record, or
    // levels taken under a factor would count at the game's price and the game would reset the whole tree. The answer is
    // the game's own "not ready yet" (S 0xe01e8: out[0] = 1, the value at +4 and the verdict at +8 = 0, as while the
    // player's knowledge loads): its caller (player_skilltree S 0xd4886 / C 0x2e88e6) skips that player for this step,
    // keeps `initialized` 0 and calls the check again next step. Nothing else runs: the guard's strip comes with the
    // check that judges.
    if (iter && ev.out && shadow::login_waits(login_list(iter))) {
        auto* o = static_cast<uint8_t*>(ev.out);
        o[0] = 1;
        std::memset(o + 4, 0, 4);
        o[8] = 0;
        ev.cancel(ev.out);
        return;
    }
    // kiln#323: if the save has native nodes that a shadow bridge in this tree could connect, hold LoginCheck briefly
    // until Kiln.Skills loads the character's carried gameShadow so repair_list does not strip them prematurely.
    if (iter && ev.out && g_guard_on.load(std::memory_order_relaxed)) {
        uint32_t peek_ids[256];
        uint8_t peek_levels[256];
        uint8_t* u = nullptr;
        if (read_list(iter, peek_ids, peek_levels, &u) && shadow::shadow_login_waits(u, peek_ids, peek_levels, 256)) {
            auto* o = static_cast<uint8_t*>(ev.out);
            o[0] = 1;
            std::memset(o + 4, 0, 4);
            o[8] = 0;
            ev.cancel(ev.out);
            return;
        }
    }
    if (g_guard_on.load(std::memory_order_relaxed) && iter) {
        uint32_t ids[16] = {};
        uint8_t levels[16] = {};
        uint32_t sids[256];
        uint8_t slevels[256];
        int n_shadow = 0;
        uintptr_t comp = 0;
        const int n_all = strip_raw(iter, ids, levels, &comp, sids, slevels, &n_shadow);
        for (int k = 0; k < n_shadow && n_all > 0; ++k)
            if (!shadow::migrate(reinterpret_cast<void*>(comp), sids[k], slevels[k]))
                SW("a character's save holds 0x%08x (level %u), a shadow node of this tree, but its player is not known yet: it could not be "
                   "moved into the shadow table, and its points are free again", sids[k], static_cast<unsigned>(slevels[k] >> 5));
        const int n = n_all > 0 ? n_all - n_shadow : n_all;
        if (n < 0) {
            g_guard_on = false;
            set_reason("the login guard faulted (%d): off", n);
        } else if (n > 0) {
            g_stripped.fetch_add(static_cast<uint64_t>(n));
            std::lock_guard lock(g_strip_mu);
            KilnSkillsStrip& s = g_strips.add(g_step.load());
            s.count = static_cast<uint32_t>(n);
            std::memcpy(s.ids, ids, sizeof ids);
            std::memcpy(s.levels, levels, sizeof levels);
            g_strip_pending.push_back({s.seq, comp});
        }
    }
    // kiln#236: an edited tree: the list is repaired by the game's own rules before the game judges it
    if (g_guard_on.load(std::memory_order_relaxed) && iter) {
        std::shared_ptr<const repair::Graph> graph;
        {
            std::lock_guard lock(g_repair_mu);
            graph = g_repair;
        }
        if (graph) repair_list(iter, *graph);
    }
    // The game judges the native tree only: shadow costs are Kiln's to check, so they can't reset a valid native tree.
    if (t_login_check.depth < LoginCheckStack::kCap) {
        t_login_check.frames[t_login_check.depth++] = LoginCheckFrame{ev.out, ev.iter};
        shadow::native_costs_only(true);
    }
}

void on_login_after(gf::skills::loginCheck::AfterEvent& ev) {
    if (t_login_check.depth == 0) return;
    const LoginCheckFrame& top = t_login_check.frames[t_login_check.depth - 1];
    if (top.out != ev.out || top.iter != ev.iter) return;
    --t_login_check.depth;
    if (!ev.cancelled() && !ev.unwinding()) {
        handle_failed_check(static_cast<uint8_t*>(ev.out), static_cast<uint8_t*>(ev.iter));
        const auto* out = static_cast<const uint8_t*>(ev.out);
        if (out && out[0] == 0 && out[8] != 0) trim_passed(static_cast<uint8_t*>(ev.iter));
    }
    shadow::native_costs_only(false);
}

// ------------------------------------------------------------------------------------------------ the table -----
void fill(char* buf, size_t cap, size_t* out_len, const std::string& s) {
    if (out_len) *out_len = s.size();
    if (buf && cap) {
        const size_t n = std::min(cap - 1, s.size());
        std::memcpy(buf, s.data(), n);
        buf[n] = 0;
    }
}
KilnResult fill_r(char* buf, size_t cap, size_t* out_len, const std::string& s) {
    fill(buf, cap, out_len, s);
    return buf && cap > s.size() ? KILN_OK : (buf ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK);
}

KilnResult KILN_CALL t_status(KilnSkillsStatus* o) {
    if (!o || o->size < sizeof(KilnSkillsStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(reinterpret_cast<uint8_t*>(o) + 4, 0, sizeof *o - 4);
    o->tree_load = g_load_on;
    o->login_guard = g_guard_on;
    o->functions = g_fns_on;
    o->texts = g_set_texts != nullptr;
    {
        std::lock_guard lock(g_mu);
        follow_tree_locked();  // `pending` then says that the next world's tree is another one (the join check reads it again)
        o->vanilla_nodes = g_last.vanilla_nodes;
        o->vanilla_links = g_last.vanilla_links;
        o->vanilla_level_max = g_last.level_max;
        o->nodes = g_last.nodes;
        o->links = g_last.links;
        o->added_nodes = g_last.added_nodes;
        o->added_links = g_last.added_links;
        o->free_nodes = g_last.free_native_slots();
        o->free_levels = g_last.free_levels;
        for (auto& d : g_defs) {
            if (d->state == kOrphaned) continue;
            ++o->defined;
            o->refused += d->state == kError;
            o->pending += d->state == kPending || (d->state == kDefined && g_builds);
        }
        for (auto& e : g_edits) {  // kiln#236: edits of game nodes count as definitions too
            if (e->state == kOrphaned) continue;
            ++o->defined;
            o->refused += e->state == kError;
            o->pending += e->state == kPending || (e->state == kDefined && g_builds);
        }
        o->worlds = static_cast<uint32_t>(g_worlds);
        o->builds = static_cast<uint32_t>(g_builds);
    }
    o->stripped = g_stripped.load();
    o->shadow = static_cast<uint8_t>(shadow::level());
    {
        uint32_t sn = 0;
        shadow::t_nodes(nullptr, 0, &sn);
        o->shadow_nodes = sn;
    }
    {
        std::lock_guard lock(g_strip_mu);
        o->strip_seq = g_strips.newest();
    }
    std::lock_guard lock(g_reason_mu);
    std::snprintf(o->reason, sizeof o->reason, "%s", g_reason.empty() ? shadow::why_off().c_str() : g_reason.c_str());
    return KILN_OK;
}

KilnResult KILN_CALL t_define(KilnOwner owner, KilnStr text, char* report, size_t cap, size_t* out_len) {
    json rep = json::object();
    json nodes_rep = json::array();
    json j = json::parse(std::string(text.ptr ? text.ptr : "", text.len), nullptr, false, true);
    std::string mod;
    json nodes;
    bool cache = true;  // "cache": false (the registry's nodes, defined again at every start): never in the next boot's cache
    // dev.32 G6b: "links": [{"from": <node>, "to": <node>}] links between nodes the tree has (the skills registry's links of game
    // nodes); they replace the owner's earlier ones, are never cached, and go into the tree the next world loads
    json links;
    json edits;  // kiln#236: "edits": [{"node": "0x<id>", ...}] edits of game nodes (cached like the nodes)
    // kiln#283: "labels": [...] the SKILLS page's labels (client look); they replace the owner's earlier ones, are never cached
    json labels;
    if (j.is_array()) nodes = j;
    else if (j.is_object() && (j.contains("nodes") || j.contains("links") || j.contains("edits") || j.contains("labels"))) {
        nodes = j.contains("nodes") ? j["nodes"] : json::array();
        if (j.contains("links")) links = j["links"];
        if (j.contains("edits")) edits = j["edits"];
        if (j.contains("labels")) labels = j["labels"];
        if (j.contains("mod") && j["mod"].is_string()) mod = j["mod"].get<std::string>();
        if (j.contains("cache") && j["cache"].is_boolean()) cache = j["cache"].get<bool>();
    } else if (j.is_object()) nodes = json::array({j});
    if (!nodes.is_array() || (!links.is_null() && !links.is_array()) || (!edits.is_null() && !edits.is_array()) ||
        (!labels.is_null() && !labels.is_array())) {
        rep["ok"] = false;
        rep["error"] = "expected a node object, an array of them, or {\"nodes\": [...], \"links\": [{\"from\", \"to\"}], \"edits\": [...], "
                       "\"labels\": [...]}";
        fill(report, cap, out_len, rep.dump());
        return KILN_ERR_INVALID_ARGUMENT;
    }
    std::vector<std::unique_ptr<LinkDef>> new_links;
    json links_rep = json::array();
    json edits_rep = json::array();
    for (const json& l : links.is_array() ? links : json::array()) {
        auto d = std::make_unique<LinkDef>();
        d->owner = owner, d->owner_id = mod;
        if (l.is_object() && l.contains("from") && l["from"].is_string() && l.contains("to") && l["to"].is_string())
            d->from = l["from"].get<std::string>(), d->to = l["to"].get<std::string>();
        json r = {{"from", d->from}, {"to", d->to}, {"state", "defined"}};
        if (d->from.empty() || d->to.empty()) r["state"] = "error", r["error"] = "a link names its two nodes: {\"from\", \"to\"}";
        else new_links.push_back(std::move(d));
        links_rep.push_back(std::move(r));
    }
    int n = 0, nl = 0;
    json labels_rep = json::array();
    bool live = false;
    {
        std::lock_guard lock(g_mu);
        if (labels.is_array()) {  // kiln#283: the owner's code labels, all of them
            std::erase_if(g_labels, [&](const LabelEntry& x) { return x.owner == owner && x.code; });
            nl = load_labels(owner, mod, "code", true, labels, &labels_rep);
            push_labels_locked();
        }
        if (links.is_array()) {  // the owner's links, all of them
            std::erase_if(g_links, [&](const std::unique_ptr<LinkDef>& l) { return l->owner == owner; });
            n += static_cast<int>(new_links.size());
            for (auto& l : new_links) g_links.push_back(std::move(l));
            g_dirty = true;
        }
        n += load_nodes(owner, mod, "code", nodes, fs::path(widen(api_path(KILN_PATH_KILN))), &nodes_rep);
        if (edits.is_array()) n += load_edits(owner, mod, "code", edits, fs::path(widen(api_path(KILN_PATH_KILN))), &edits_rep);
        push_pools_locked();
        live = !g_live.empty() || g_builds;
        if (live) {
            for (auto& d : g_defs)
                if (d->owner == owner && d->state == kDefined) d->state = kPending;
            for (auto& e : g_edits)
                if (e->owner == owner && e->state == kDefined) e->state = kPending;
        }
        if (!mod.empty() && cache) {
            if (g_code_fresh.insert(mod).second) g_code_json[mod].clear(), g_code_edits[mod].clear();  // this run's code, not the last's
            for (const json& e : nodes) {
                uint8_t g[16];
                if (e.is_object() && e.contains("guid") && e["guid"].is_string() && guid_parse(e["guid"].get<std::string>(), g))
                    g_code_json[mod][guid_str(g)] = e;
            }
            const json& el = edits.is_array() ? edits : json::array();
            for (size_t i = 0; i < el.size(); ++i) {
                // a refused edit (one its mod's files make of the node, one that does not parse) is not cached: load_edits reports
                // every edit in order
                if (i < edits_rep.size() && edits_rep[i].value("state", std::string()) == "error") continue;
                EditDef probe;
                std::string why;
                if (parse_edit(el[i], &probe, &why)) g_code_edits[mod][hex32(probe.node)] = el[i];  // a node's later edit replaces it
            }
            save_cache(mod);
        }
        for (json& r : nodes_rep)
            if (live && r.value("state", "") != "error") r["state"] = "pending";
        for (json& r : edits_rep)
            if (live && r.value("state", "") != "error") r["state"] = "pending";
    }
    if (live && n)
        SI("%d game-tree node(s) defined after a world read its tree: in the tree at the next world load%s", n,
           mod.empty() || !cache ? "" : " (cached for the next start)");
    rep["ok"] = n > 0 || nl > 0 || (links.is_array() && links.empty() && nodes.empty()) ||
                (labels.is_array() && labels.empty() && nodes.empty());  // an empty "links" / "labels": the owner's are taken back
    rep["nodes"] = nodes_rep;
    if (links.is_array()) rep["links"] = links_rep;
    if (edits.is_array()) rep["edits"] = edits_rep;
    if (labels.is_array()) rep["labels"] = labels_rep;
    fill(report, cap, out_len, rep.dump());
    return rep["ok"].get<bool>() ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

uint32_t KILN_CALL t_undefine_owner(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    uint32_t n = 0;
    for (auto& d : g_defs)
        if (d->owner == owner && d->state != kOrphaned) d->state = kOrphaned, ++n, g_dirty = true;
    for (auto& l : g_links)  // G6b: its links too
        if (l->owner == owner && l->state != kOrphaned) l->state = kOrphaned, ++n, g_dirty = true;
    for (auto& e : g_edits)  // kiln#236: its edits of game nodes
        if (e->owner == owner && e->state != kOrphaned) e->state = kOrphaned, ++n, g_dirty = true;
    const size_t labels = g_labels.size();  // kiln#283: its labels of the SKILLS page (look only: gone from the next frame)
    std::erase_if(g_labels, [&](const LabelEntry& x) { return x.owner == owner; });
    if (g_labels.size() != labels) n += static_cast<uint32_t>(labels - g_labels.size()), push_labels_locked();
    push_pools_locked();
    return n;
}

KilnResult KILN_CALL t_definitions(char* buf, size_t cap, size_t* out_len) {
    json a = json::array();
    {
        std::lock_guard lock(g_mu);
        for (auto& d : g_defs) {
            json e = {{"guid", guid_str(d->node.guid)}, {"id", hex32(d->node.id)}, {"name", d->node.name},
                      {"owner", d->owner_id}, {"source", d->source}, {"state", state_name(d->state)}};
            if (d->index >= 0) e["index"] = d->index;
            if (d->level_index >= 0) e["levelIndex"] = d->level_index;
            if (d->shadow) e["shadow"] = true;
            if (!d->error.empty()) e["error"] = d->error;
            if (d->tag[0]) e["nameTag"] = hex32(d->tag[0]);
            // the links as defined (a game node's "0x<id>", a node GUID or a Kiln node's name): which node hangs on which
            if (!d->node.from.empty()) e["from"] = d->node.from;
            if (!d->node.to.empty()) e["to"] = d->node.to;
            if (d->node.entry) e["entry"] = true;
            if (d->node.type == kRoot) e["root"] = true;  // kiln#355: a mod's root (a section's start)
            if (!d->node.link_color.is_null()) e["linkColor"] = d->node.link_color;
            if (!d->node.pool.empty()) e["pool"] = d->node.pool;
            a.push_back(e);
        }
        // kiln#236: the edits of game nodes, as {"edit": "0x<node>", ...}
        for (auto& x : g_edits) {
            json e = {{"edit", hex32(x->node)}, {"owner", x->owner_id}, {"source", x->source}, {"state", state_name(x->state)}};
            if (!x->error.empty()) e["error"] = x->error;
            if (!x->notes.empty()) e["notes"] = x->notes;
            if (x->hidden == 1) e["hidden"] = true;
            if (!x->color.is_null()) e["color"] = x->color;
            if (!x->link_color.is_null()) e["linkColor"] = x->link_color;
            if (x->has_pool) e["pool"] = x->pool;
            a.push_back(e);
        }
        // kiln#283: the SKILLS page's labels, as {"label": "0x<game tag>" | "<name>", ...}
        for (const LabelEntry& x : g_labels) {
            json e = {{"label", x.def.game ? hex32(x.def.target_tag) : x.def.name}, {"owner", x.def.owner_id}, {"source", x.def.source},
                      {"state", "defined"}, {"tag", hex32(look::fnv1a32(x.def.guid, 16))}};
            if (x.def.hidden == 1) e["hidden"] = true;
            a.push_back(e);
        }
    }
    return fill_r(buf, cap, out_len, a.dump());
}

uint32_t rd32le(const uint8_t* p) {
    uint32_t v;
    std::memcpy(&v, p, 4);
    return v;
}

void* server_tree() {
    const uintptr_t w = g_api->server_world();
    return w ? reinterpret_cast<void*>(g_api->singleton(w, kstr("g38_skilltree::SkillTree"))) : nullptr;
}

KilnResult KILN_CALL t_tree(uint32_t flags, char* buf, size_t cap, size_t* out_len) {
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_fns_on) return KILN_ERR_UNAVAILABLE;
    void* T = server_tree();
    if (!T) return KILN_ERR_NOT_FOUND;
    const uintptr_t t = reinterpret_cast<uintptr_t>(T);
    uint64_t idp = 0, cnt = 0, data = 0;
    if (!rd(t + L.ids, &idp) || !rd(t + L.ids + 8, &cnt) || !rd(t + L.data, &data) || !data || cnt > 4096)
        return KILN_ERR_NOT_FOUND;
    std::set<uint32_t> kiln_ids;
    {
        std::lock_guard lock(g_mu);
        for (auto& d : g_defs)
            if (d->state == kInTree || d->state == kPending) kiln_ids.insert(d->node.id);
    }
    json nodes = json::array();
    bool fault = false;
    uint32_t kiln_n = 0;
    for (uint64_t i = 0; i < cnt && !fault; ++i) {
        uint32_t id = 0;
        if (!rd(idp + i * 4, &id)) break;
        const bool mine = kiln_ids.count(id) != 0;
        kiln_n += mine;
        if ((flags & 1) && !mine) continue;
        const uint8_t* n = g_node(id, T, &fault);
        json e = {{"index", i}, {"id", hex32(id)}, {"kiln", mine}, {"shadow", shadow::is_shadow(id)}};
        uint8_t b[kNode];
        if (n && g_read(n, b, kNode)) {
            float x, y;
            uint16_t c;
            uint32_t in, out;
            std::memcpy(&x, b + F::pos, 4);
            std::memcpy(&y, b + F::pos + 4, 4);
            std::memcpy(&c, b + F::cost, 2);
            std::memcpy(&in, b + F::in + 4, 4);
            std::memcpy(&out, b + F::out + 4, 4);
            e["type"] = b[F::type];
            e["class"] = b[F::cls];
            e["cost"] = c;
            e["maxLevel"] = b[F::max_level];
            e["levelIndex"] = b[F::level_index];
            e["x"] = x;
            e["y"] = y;
            e["in"] = in;
            e["out"] = out;
            uint8_t zero[16] = {};
            e["program"] = std::memcmp(b + F::impact, zero, 16) ? guid_str(b + F::impact) : "";
            e["icon"] = guid_str(b + F::icon_act);
            e["iconInactive"] = guid_str(b + F::icon_in);
            e["name"] = hex32(rd32le(b + F::name));
        } else {
            e["missing"] = true;  // the game's NodeById did not find it
        }
        nodes.push_back(e);
    }
    uint32_t nm = 0, lm = 0, im = 0;
    uint64_t nc = 0, lc = 0, ic = 0;
    rd(t + L.node_map + kMapCount, &nm);
    rd(t + L.link_map + kMapCount, &lm);
    rd(t + L.index_map + kMapCount, &im);
    rd(t + L.node_map + kMapCap, &nc);
    rd(t + L.link_map + kMapCap, &lc);
    rd(t + L.index_map + kMapCap, &ic);
    json j = {{"world", "server"},
              {"count", cnt},
              {"kiln", kiln_n},
              {"nodes", nodes},
              {"maps", {{"nodes", nm}, {"nodesCap", nc}, {"links", lm}, {"linksCap", lc}, {"index", im}, {"indexCap", ic}}},
              {"data", hex32(static_cast<uint32_t>(data))}};
    return fill_r(buf, cap, out_len, j.dump());
}

int index_in(void* T, uint32_t id) {
    uint64_t idp = 0, cnt = 0;
    const uintptr_t t = reinterpret_cast<uintptr_t>(T);
    if (!rd(t + L.ids, &idp) || !rd(t + L.ids + 8, &cnt) || cnt > 4096) return -1;
    for (uint64_t i = 0; i < cnt; ++i) {
        uint32_t v = 0;
        if (!rd(idp + i * 4, &v)) return -1;
        if (v == id) return static_cast<int>(i);
    }
    return -1;
}

KilnResult KILN_CALL t_simulate(const KilnSkillsSimStep* steps, uint32_t count, KilnSkillsSimResult* out) {
    if (!steps || !out || count > 256) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!g_fns_on) return KILN_ERR_UNAVAILABLE;
    void* T = server_tree();
    if (!T) return KILN_ERR_NOT_FOUND;
    alignas(8) static uint8_t u[kUnlocked];
    alignas(8) static uint8_t ui[kUi];
    std::memset(u, 0, sizeof u);
    std::memset(ui, 0, sizeof ui);
    u[0] = 1;
    for (uint32_t i = 0; i < count; ++i) {
        KilnSkillsSimResult& r = out[i];
        std::memset(&r, 0, sizeof r);
        r.op = steps[i].op;
        r.node = steps[i].node;
        bool fault = false;
        r.known = g_node(r.node, T, &fault) != nullptr;
        r.index = index_in(T, r.node);
        {
            const auto rr = gf::skills::reachable::call(g_owner, r.node, ui, T);
            r.reachable = rr.ok() && rr.value;
        }
        switch (r.op) {
        case KILN_SKILLS_SIM_UNLOCK: {
            const auto rs = r.reachable ? gf::skills::nodeSet::call(g_owner, r.node, u, true, T) : gf::CallResult<bool>{};
            r.ok = rs.ok() && rs.value;
            break;
        }
        case KILN_SKILLS_SIM_UNLOCK_FORCE: {
            const auto rs = gf::skills::nodeSet::call(g_owner, r.node, u, true, T);
            r.ok = rs.ok() && rs.value;
            break;
        }
        case KILN_SKILLS_SIM_LOCK: {
            const auto rs = gf::skills::nodeSet::call(g_owner, r.node, u, false, T);
            r.ok = rs.ok() && rs.value;
            break;
        }
        case KILN_SKILLS_SIM_ADD_RAW:
            for (int s = 0; s < 256; ++s) {
                uint32_t id;
                std::memcpy(&id, u + kU_Ids + s * 4, 4);
                if (id) continue;
                std::memcpy(u + kU_Ids + s * 4, &r.node, 4);
                u[kU_Levels + s] = 0x20;
                r.ok = 1;
                break;
            }
            break;
        case KILN_SKILLS_SIM_STRIP:
            for (int s = 0; s < 256; ++s) {
                uint32_t id;
                std::memcpy(&id, u + kU_Ids + s * 4, 4);
                if (!id || g_node(id, T, &fault)) continue;
                std::memset(u + kU_Ids + s * 4, 0, 4);
                u[kU_Levels + s] = 0;
                ++r.stripped;
            }
            r.ok = !fault;
            break;
        case KILN_SKILLS_SIM_REPAIR: {  // kiln#236: what the login guard's repair does to this list, by the served tree's graph
            std::shared_ptr<const repair::Graph> graph;
            {
                std::lock_guard lock(g_repair_mu);
                graph = g_repair;
            }
            if (graph) {
                uint32_t ids[256];
                std::memcpy(ids, u + kU_Ids, sizeof ids);
                const repair::Plan plan = repair::plan(*graph, ids, u + kU_Levels, 256);
                for (int s : plan.strip) std::memset(u + kU_Ids + s * 4, 0, 4), u[kU_Levels + s] = 0;
                for (auto& [s, byte] : plan.levels) u[kU_Levels + s] = byte;
                r.stripped = static_cast<uint32_t>(plan.strip.size() + plan.levels.size());
            }
            r.ok = graph != nullptr;
            break;
        }
        default:
            r.ok = 1;
        }
        ++u[kU_Change];
        std::memset(ui, 0, sizeof ui);
        {
            const auto rb = gf::skills::uiRebuild::call(g_owner, ui, u, T);
            r.rebuild = rb.ok() && rb.value;
            const auto rc = r.rebuild ? gf::skills::treeConnected::call(g_owner, ui, T) : gf::CallResult<bool>{};
            r.connected = rc.ok() && rc.value;
            const auto rl = gf::skills::levelsValid::call(g_owner, u, ui, T);
            r.levels = rl.ok() && rl.value;
        }
        r.spent = r.rebuild ? static_cast<int32_t>(g_spent(ui, ui + kUi_Levels, T)) : -1;
        for (int k = 0; k < 4; ++k) {
            uint64_t m;
            std::memcpy(&m, ui + k * 8, 8);
            r.nodes += static_cast<uint32_t>(__builtin_popcountll(m));
        }
        for (int s = 0; s < 256; ++s) {
            uint32_t id;
            std::memcpy(&id, u + kU_Ids + s * 4, 4);
            if (id == r.node) r.level = static_cast<uint8_t>(u[kU_Levels + s] >> 5);
        }
        if (fault) return KILN_ERR_INTERNAL;
    }
    return KILN_OK;
}

KilnResult KILN_CALL t_strips(uint64_t after, KilnSkillsStrip* out, uint32_t capacity, uint32_t* out_count) {
    std::lock_guard lock(g_strip_mu);
    const std::vector<KilnSkillsStrip> v = g_strips.after(after);
    if (out_count) *out_count = static_cast<uint32_t>(v.size());
    for (uint32_t i = 0; i < v.size() && i < capacity && out; ++i) out[i] = v[i];
    return v.size() > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

// kiln#236 review: the game's resource before a world read it (a client's join handshake can come before its world loads the tree):
// by the GUID a world asked for, else the game's own skill tree. Caller holds g_mu. False when kiln.assets has no such resource.
bool read_vanilla_locked() {
    if (!g_vanilla.empty()) return true;
    if (!A) return false;
    KilnAssetKey key{};
    if (g_have_key) std::memcpy(key.guid, g_key_guid, 16);
    else if (!guid_parse("108ac23f-a77d-4f18-bfac-acc397edaaf0", key.guid)) return false;
    // keen::SkillTreeResource
    key.type = 0xe4b6994fu;
    size_t n = 0;
    KilnResult r = A->resource_read(&key, nullptr, 0, &n);
    if ((r != KILN_OK && r != KILN_ERR_BUFFER_TOO_SMALL) || n <= 16 || n >= (64u << 20)) return false;
    std::vector<uint8_t> v(n);
    if (A->resource_read(&key, v.data(), n, &n) != KILN_OK || n != v.size()) return false;
    g_vanilla = std::move(v);
    std::memcpy(g_vanilla_guid, key.guid, 16);
    const json sm = summary(g_vanilla.data(), g_vanilla.size());
    SI("the game's skill tree %s (read before a world did): %s nodes, %s links, levelIndex up to %s (%zu bytes)", guid_str(key.guid).c_str(),
       sm.value("nodes", json(0)).dump().c_str(), sm.value("links", json(0)).dump().c_str(), sm.value("levelMax", json(0)).dump().c_str(),
       g_vanilla.size());
    return true;
}

KilnResult KILN_CALL t_resource(uint32_t which, void* buffer, size_t cap, size_t* out_len, char* report, size_t rcap) {
    std::vector<uint8_t> bytes;
    std::set<uint32_t> edited;  // kiln#236: the game nodes edits changed or hid (the round trip allows them to differ)
    std::set<uint32_t> shadow_ids;  // its shadow nodes (Kiln's state, no mask bit)
    json rep;
    {
        std::unique_lock lock(g_mu);
        if (which == 3) follow_tree_locked();
        if (g_vanilla.empty() && !read_vanilla_locked()) return KILN_ERR_NOT_FOUND;
        if ((which == 0 || which == 3) && !g_prepared.load(std::memory_order_acquire)) {
            lock.unlock();
            run_prepare_once();
            lock.lock();
        }
        // 3 (kiln#236): the tree this process's next world loads: a new build when the definitions changed and no world holds the
        // tree, else what is served now (the game's own when nothing is)
        const bool next_builds = which == 3 && g_load_on.load() && (g_builds == 0 || (g_dirty && g_live.empty()));  // no loader detour: the game's
        if (which == 1 || (which == 3 && !next_builds && !g_served)) {
            bytes = g_vanilla;
        } else if ((which == 0 || which == 3) && g_served && !next_builds) {
            bytes = g_built;  // exactly what the game reads
            edited = g_last.edited;
            for (const ShadowNode& x : g_last.shadow) shadow_ids.insert(x.id);
        } else {
            // 0: what would be served now (a scratch build of copies of the definitions); 2: the copy path with no
            // additions (every node and link array rebuilt, nothing added)
            std::vector<Def> copy;
            std::vector<LinkDef> lcopy;
            std::vector<EditDef> ecopy;
            if (which != 2) {
                for (auto& d : g_defs) copy.push_back(*d);
                for (auto& l : g_links) lcopy.push_back(*l);
                for (auto& e : g_edits) ecopy.push_back(*e);
            }
            std::vector<Def*> ds;
            for (auto& d : copy) ds.push_back(&d);
            std::vector<LinkDef*> ls;
            for (auto& l : lcopy) ls.push_back(&l);
            std::vector<EditDef*> es;
            for (auto& e : ecopy) es.push_back(&e);
            guard_icons(ds, es);
            const uint32_t need = g_api->side() == KILN_SIDE_CLIENT ? 2u : 1u;
            Built b = build(g_vanilla.data(), g_vanilla.size(), ds, which == 2, g_set_texts != nullptr, shadow::level() >= need, &ls, &es);
            bytes = std::move(b.bytes);
            edited = std::move(b.edited);
            for (const ShadowNode& x : b.shadow) shadow_ids.insert(x.id);
        }
        if (report) {
            rep = verify(g_vanilla.data(), g_vanilla.size(), bytes.data(), bytes.size(), &edited);
            rep["vanillaIdentical"] = bytes == g_vanilla;
            rep["served"] = g_served && bytes == g_built;
            // kiln#236: what masks and level bytes depend on (a Kiln client and its server compare it), and why a client without Kiln
            // would read them on other nodes ("" when it reads them right)
            rep["layout"] = layout_digest(bytes.data(), bytes.size(), &shadow_ids);
            rep["vanillaClients"] = vanilla_mismatch(g_vanilla.data(), g_vanilla.size(), bytes.data(), bytes.size(), &shadow_ids);
            rep["shadow"] = shadow_ids.size();
        }
    }
    if (report) fill(report, rcap, nullptr, rep.dump());
    if (out_len) *out_len = bytes.size();
    if (!buffer) return KILN_OK;
    if (cap < bytes.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, bytes.data(), bytes.size());
    return KILN_OK;
}

uint32_t KILN_CALL t_shadow_on() { return shadow::level(); }
KilnResult KILN_CALL t_shadow_nodes(uint32_t* o, uint32_t c, uint32_t* n) { return shadow::t_nodes(o, c, n); }
KilnResult KILN_CALL t_shadow_get(uint32_t w, KilnEntity e, KilnSkillsShadowEntry* o, uint32_t c, uint32_t* n) {
    return shadow::t_get(w, e, o, c, n);
}
KilnResult KILN_CALL t_shadow_set(uint32_t w, KilnEntity e, const KilnSkillsShadowEntry* in, uint32_t n) {
    return shadow::t_set(w, e, in, n);
}
KilnResult KILN_CALL t_shadow_changes(uint64_t a, KilnSkillsShadowChange* o, uint32_t c, uint32_t* n) {
    return shadow::t_changes(a, o, c, n);
}
KilnResult KILN_CALL t_shadow_scope(uint32_t w, KilnEntity e) { return shadow::t_scope(w, e); }
KilnResult KILN_CALL t_shadow_level(uint32_t w, KilnEntity e, uint32_t node, uint32_t* l, uint32_t* m) {
    return shadow::t_level(w, e, node, l, m);
}
KilnResult KILN_CALL t_shadow_reset(uint32_t w, KilnEntity e, uint32_t* l) { return shadow::t_reset(w, e, l); }
KilnResult KILN_CALL t_shadow_linked(uint32_t w, KilnEntity e, const void* ui, void* tree, uint32_t without, int32_t* ok) {
    return shadow::t_linked(w, e, ui, tree, without, ok);
}
KilnResult KILN_CALL t_spent(KilnEntity e, int32_t* o) { return shadow::t_spent(e, o); }
KilnResult KILN_CALL t_is_unlocked(KilnEntity e, uint32_t node, int32_t* u, int32_t* r) {
    return shadow::t_is_unlocked(e, node, u, r);
}

// Where game_request reads and writes (game_request.h): resolved from the build's reflection (kiln.types) in on_ready, and
// again at a request while kiln.types had not answered yet. sigdb's skills/input.unlock (the game's input handler's own
// read of skillId, captured per build) must agree with it. kiln#175: the PlayerInput size 1472 compiled in here refused
// every request on server 27054986 / client 27054636 / 27063612 (1480 B there; the action did not move).
std::mutex g_req_mu;
std::shared_ptr<const request::Layout> g_req;
bool g_handler_captured = false;
int64_t g_handler_unlock = 0;
std::shared_ptr<const request::Layout> request_layout() {
    std::lock_guard lock(g_req_mu);
    if (!g_req || !g_req->types) {
        auto L = std::make_shared<request::Layout>(request::resolve(kiln::game_enum::types(g_api)));
        if (L->input_why.empty()) L->input_why = request::check_handler(L->input, g_handler_captured, g_handler_unlock);
        g_req = std::move(L);
    }
    return g_req;
}
// A request refused for its part's layout: said once per op, so GameTree.GameRequest's false has a reason in kiln.log.
std::atomic<uint32_t> g_req_told{0};
KilnResult refuse_request(uint32_t op, const std::string& why) {
    if (!(g_req_told.fetch_or(1u << op) & (1u << op)))
        SW("GameTree.GameRequest op %u is off on this build: %s", op, why.c_str());
    return KILN_ERR_UNAVAILABLE;
}
KilnResult write_input(uint8_t* in, const request::Input& L, uint32_t op, uint32_t node, KilnEntity entity, std::string* why) {
    __try {
        return request::write_unlock(in, L, op, node, P, entity, why);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return KILN_ERR_INTERNAL;
    }
}
bool set_initialized(uint8_t* u, const request::Unlocked& L) {
    __try {
        u[L.initialized] = 1;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool put_in_list(uint8_t* u, const request::Unlocked& L, uint32_t node, uint32_t level) {
    __try {
        for (uint32_t i = 0; i < L.slots; ++i) {
            uint32_t id;
            std::memcpy(&id, u + L.ids + i * sizeof id, sizeof id);
            if (id != 0 && id != node) continue;
            std::memcpy(u + L.ids + i * sizeof id, &node, sizeof node);
            u[L.levels + i] = static_cast<uint8_t>(level << 5);
            return true;
        }
        return false;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
int shadow_ids_in_list(uint8_t* u, const request::Unlocked& L, int* slots, uint32_t* ids, uint8_t* levels) {
    __try {
        int n = 0;
        for (uint32_t i = 0; i < L.slots; ++i) {
            uint32_t id;
            std::memcpy(&id, u + L.ids + i * sizeof id, sizeof id);
            if (!id || !shadow::is_shadow(id)) continue;
            slots[n] = static_cast<int>(i), ids[n] = id, levels[n] = u[L.levels + i], ++n;
        }
        return n;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
bool clear_list_slots(uint8_t* u, const request::Unlocked& L, const int* slots, int n) {
    __try {
        for (int k = 0; k < n; ++k) {
            std::memset(u + L.ids + slots[k] * sizeof(uint32_t), 0, sizeof(uint32_t));
            u[L.levels + slots[k]] = 0;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool login_guard_lab(uint8_t* u, const request::Unlocked& L) {
    std::vector<int> slots(L.slots);
    std::vector<uint32_t> ids(L.slots);
    std::vector<uint8_t> levels(L.slots);
    const int n = shadow_ids_in_list(u, L, slots.data(), ids.data(), levels.data());
    if (n < 0 || !clear_list_slots(u, L, slots.data(), n)) return false;
    for (int k = 0; k < n; ++k) shadow::migrate(u, ids[k], levels[k]);
    return true;
}
bool poke_byte(uint8_t* at, uint8_t value) {
    __try {
        *at = value;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// Requests 3 and up change a player or item entity's components directly, which only a test has any use for. They run where <kiln>/data/skills/lab-ops exists,
// which a test server's deployment or its test mod creates; everywhere else they are refused. Read at each call, so a test can turn it off.
bool lab_ops_on() {
    if (GetFileAttributesW(widen(api_path(KILN_PATH_DATA) + "\\skills\\lab-ops").c_str()) != INVALID_FILE_ATTRIBUTES) return true;
    static std::atomic<bool> told{false};
    if (!told.exchange(true)) SW("a test-only request was refused: <kiln>/data/skills/lab-ops does not exist");
    return false;
}

// Which inventory slot a player entity's equipment slot is (keen::ecs::SlotSelection.equipment: one InventorySlotId
// { entityId, slotIndex } per slot, 20 on every build so far; game_request.h reads the layout from the build).
// A player-template entity spawned for a test has none set, a join sets them. So it only runs on a player entity whose
// slots this has written or are all empty: never on a joined player.
std::set<KilnEntity> g_lab_equipped;
KilnResult lab_equip(KilnEntity e, const request::Equip& L, uint32_t slot, uint32_t node) {
    if (slot >= L.count) return KILN_ERR_INVALID_ARGUMENT;
    uint32_t sz = 0;
    if (!W->component(e, W->component_hash(kstr("PlayerState")), &sz) || sz != L.player_state) return KILN_ERR_NOT_FOUND;
    auto* c = const_cast<uint8_t*>(static_cast<const uint8_t*>(W->component(e, W->component_hash(kstr("SlotSelection")), &sz)));
    if (!c || sz != L.size) return KILN_ERR_NOT_FOUND;
    if (!g_lab_equipped.count(e))
        for (uint32_t i = 0; i < L.bytes; ++i)
            if (c[L.at + i]) return KILN_ERR_INVALID_ARGUMENT;
    uint8_t* at = c + L.at + slot * L.stride;
    const uint32_t entity = node & 0xffffff;  // the API's packing: the inventory's entity, the slot's index in the top byte
    bool ok = true;
    for (uint32_t i = 0; i < sizeof entity; ++i) ok = ok && poke_byte(at + L.entity + i, static_cast<uint8_t>(entity >> (i * 8)));
    ok = ok && poke_byte(at + L.index, static_cast<uint8_t>(node >> 24));
    if (ok) g_lab_equipped.insert(e);
    return ok ? KILN_OK : KILN_ERR_INTERNAL;
}
KilnResult KILN_CALL t_game_request(KilnEntity e, uint32_t op_and_level, uint32_t node) {
    const uint32_t op = op_and_level & 0xff, level = op_and_level >> 8;
    if (op > 8) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!W) return KILN_ERR_UNAVAILABLE;
    if (op >= 3 && !lab_ops_on()) return KILN_ERR_UNAVAILABLE;
    const auto R = request_layout();
    uint32_t sz = 0;
    if (op == 8) {
        if (!R->equip_why.empty()) return refuse_request(op, R->equip_why);
        return lab_equip(e, R->equip, level, node);
    }
    if (op == 3 || op == 6 || op == 7) {
        // 3: the join check waits for the player's skill-point knowledge, which a player-template entity never gets
        // 6 (lab): a node in the entity's list as a character's save holds it (a tree from a run with another mod list)
        // 7 (lab): what the login guard does with a shadow id it finds in a character's save, at the moment the game's check runs
        if (!R->unlocked_why.empty()) return refuse_request(op, R->unlocked_why);
        auto* u = const_cast<uint8_t*>(static_cast<const uint8_t*>(W->component(e, W->component_hash(kstr("UnlockedSkillNodes")), &sz)));
        if (!u || sz != R->unlocked.size) return KILN_ERR_NOT_FOUND;
        const bool ok = op == 3 ? set_initialized(u, R->unlocked) : op == 6 ? put_in_list(u, R->unlocked, node, level) : login_guard_lab(u, R->unlocked);
        return ok ? KILN_OK : KILN_ERR_INTERNAL;
    }
    if (op == 4 || op == 5) {
        // lab: an item's unlocked enhancements (the game's upgrade pays for them), a player entity's selected hotbar slot
        const std::string& why = op == 4 ? R->perks_why : R->hotbar_why;
        if (!why.empty()) return refuse_request(op, why);
        const request::Byte& b = op == 4 ? R->perks : R->hotbar;
        auto* c = const_cast<uint8_t*>(static_cast<const uint8_t*>(
            W->component(e, W->component_hash(kstr(op == 4 ? "PerkContainerNew" : "SlotSelection")), &sz)));
        if (!c || sz != b.size) return KILN_ERR_NOT_FOUND;
        return poke_byte(c + b.at, static_cast<uint8_t>(node)) ? KILN_OK : KILN_ERR_INTERNAL;
    }
    // 0-2: PlayerInput.fromClient.unlockSkillAction, only on an entity with no client to replace this input.
    if (!R->input_why.empty()) return refuse_request(op, R->input_why);
    auto* in = const_cast<uint8_t*>(static_cast<const uint8_t*>(W->component(e, W->component_hash(kstr("PlayerInput")), &sz)));
    if (!in) return KILN_ERR_NOT_FOUND;
    if (sz != R->input.size)
        return refuse_request(op, "entity " + std::to_string(e) + "'s PlayerInput is " + std::to_string(sz) +
                                      " bytes, this build's reflection says " + std::to_string(R->input.size));
    std::string why;
    const KilnResult rc = write_input(in, R->input, op, node, e, &why);
    return rc == KILN_ERR_UNAVAILABLE ? refuse_request(op, why) : rc;
}

KilnResult KILN_CALL t_cost_set(uint32_t w, KilnEntity e, float f) { return shadow::t_cost_set(w, e, f); }
KilnResult KILN_CALL t_cost_paid(uint32_t w, KilnEntity e, KilnSkillsPaid* o, uint32_t c, uint32_t* n) {
    return shadow::t_cost_paid(w, e, o, c, n);
}
KilnResult KILN_CALL t_cost_paid_set(uint32_t w, KilnEntity e, const KilnSkillsPaid* r, uint32_t n) {
    return shadow::t_cost_paid_set(w, e, r, n);
}
KilnResult KILN_CALL t_cost_discount(uint32_t w, KilnEntity e, int32_t* o) { return shadow::t_cost_discount(w, e, o); }
KilnResult KILN_CALL t_cost_client(float f, int32_t d) { return shadow::t_cost_client(f, d); }
uint64_t KILN_CALL t_cost_seq() { return shadow::t_cost_seq(); }
KilnResult KILN_CALL t_cost_wait(int32_t on) { return shadow::t_cost_wait(on); }
KilnResult KILN_CALL t_cost_forget(uint32_t w, KilnEntity e) { return shadow::t_cost_forget(w, e); }
KilnResult KILN_CALL t_cost_unlock(uint32_t w, KilnEntity e, uint32_t node, void* tree, int32_t note, uint32_t* paid) {
    return shadow::t_cost_unlock(w, e, node, tree, note, paid);
}

uint32_t H_UNLOCKED = 0, H_PLAYERSTATE = 0;

KilnResult KILN_CALL t_disconnected_native(KilnEntity e, uint32_t* out_ids, uint32_t cap, uint32_t* out_count) {
    if (!out_count || (cap && !out_ids)) return KILN_ERR_INVALID_ARGUMENT;
    *out_count = 0;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!W || !H_UNLOCKED) return KILN_ERR_UNAVAILABLE;
    const auto R = request_layout();
    const bool use_refl = R && R->unlocked_why.empty() && R->unlocked.slots > 0 && R->unlocked.slots <= 256;
    const uint32_t expect_sz = use_refl ? R->unlocked.size : static_cast<uint32_t>(kUnlocked);
    const uint32_t ids_off = use_refl ? R->unlocked.ids : static_cast<uint32_t>(kU_Ids);
    const uint32_t levels_off = use_refl ? R->unlocked.levels : static_cast<uint32_t>(kU_Levels);
    const int slots = use_refl ? static_cast<int>(R->unlocked.slots) : 256;
    uint32_t sz = 0;
    const auto* u = static_cast<const uint8_t*>(W->component(e, H_UNLOCKED, &sz));
    if (!u || sz != expect_sz) return KILN_ERR_NOT_FOUND;
    uint32_t ids[256] = {};
    uint8_t levels[256] = {};
    if (!g_read(u + ids_off, ids, static_cast<size_t>(slots) * sizeof(uint32_t)) ||
        !g_read(u + levels_off, levels, static_cast<size_t>(slots)))
        return KILN_ERR_INTERNAL;
    repair::Plan plan;
    if (!shadow::repair_plan_for_entity(KILN_WORLD_SERVER, e, ids, levels, slots, &plan)) {
        std::shared_ptr<const repair::Graph> graph;
        {
            std::lock_guard lock(g_repair_mu);
            graph = g_repair;
        }
        if (!graph) return KILN_OK;
        plan = repair::plan(*graph, ids, levels, slots);
    }
    const uint32_t n = static_cast<uint32_t>(plan.strip.size());
    *out_count = n;
    for (uint32_t i = 0; i < n && i < cap; ++i) out_ids[i] = ids[plan.strip[i]];
    return out_ids && n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_bridge_state(int32_t set_remote, int32_t* out_active) {
    return shadow::t_bridge_state(set_remote, out_active);
}

KilnResult KILN_CALL t_base_tree(char* buf, size_t cap, size_t* out_len) {
    std::vector<uint8_t> copy;
    {
        std::lock_guard lock(g_mu);
        if (g_vanilla.empty() && !read_vanilla_locked()) return KILN_ERR_NOT_FOUND;
        copy = g_vanilla;
    }
    const json snap = base_tree_snapshot(copy.data(), copy.size());
    if (snap.contains("error")) return KILN_ERR_INTERNAL;
    return fill_r(buf, cap, out_len, snap.dump());
}

void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    {
        std::lock_guard lock(g_prepare_mu);
        if (g_prepare_owner == owner) {
            g_prepare_cb = nullptr;
            g_prepare_user = nullptr;
        }
    }
    shadow::retire_guard(owner);
    canvas::retire(owner);
}

KilnResult KILN_CALL t_set_prepare_callback(KilnOwner owner, void(KILN_CALL* cb)(void*), void* user) {
    std::lock_guard call(g_prepare_call);
    std::lock_guard lock(g_prepare_mu);
    if (cb && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    g_prepare_owner = owner;
    g_prepare_cb = cb;
    g_prepare_user = user;
    return KILN_OK;
}

KilnResult KILN_CALL t_set_unlock_guard(KilnOwner owner, KilnSkillsUnlockGuardFn cb, void* user) {
    return shadow::t_set_unlock_guard(owner, cb, user);
}
KilnResult KILN_CALL t_unlock_refusals(uint64_t after, KilnSkillsUnlockRefusal* out, uint32_t cap, uint32_t* n) {
    return shadow::t_unlock_refusals(after, out, cap, n);
}
KilnResult KILN_CALL t_last_unlock_refusal(char* buf, size_t cap, size_t* out_len) {
    return shadow::t_last_unlock_refusal(buf, cap, out_len);
}
KilnResult KILN_CALL t_unlock_force_scope(int32_t on) {
    return shadow::t_unlock_force_scope(on);
}
KilnResult KILN_CALL t_pool_define(KilnStr id, KilnStr name) { return shadow::t_pool_define(id, name); }
KilnResult KILN_CALL t_pool_remove(KilnStr id) { return shadow::t_pool_remove(id); }
KilnResult KILN_CALL t_pool_set_node(uint32_t node, KilnStr id) { return shadow::t_pool_set_node(node, id); }
KilnResult KILN_CALL t_pool_node_of(uint32_t node, char* buf, size_t cap, size_t* out_len) {
    return shadow::t_pool_node_of(node, buf, cap, out_len);
}
KilnResult KILN_CALL t_pool_set_total(uint32_t w, KilnEntity e, KilnStr id, int32_t total) {
    return shadow::t_pool_set_total(w, e, id, total);
}
KilnResult KILN_CALL t_pool_spent(uint32_t w, KilnEntity e, KilnStr id, int32_t* out) {
    return shadow::t_pool_spent(w, e, id, out);
}
KilnResult KILN_CALL t_pool_paid(uint32_t w, KilnEntity e, KilnSkillsPoolPaid* out, uint32_t cap, uint32_t* n) {
    return shadow::t_pool_paid(w, e, out, cap, n);
}
KilnResult KILN_CALL t_pool_paid_set(uint32_t w, KilnEntity e, const KilnSkillsPoolPaid* in, uint32_t n) {
    return shadow::t_pool_paid_set(w, e, in, n);
}
KilnResult KILN_CALL t_pool_wait(int32_t on) { return shadow::t_pool_wait(on); }
KilnResult KILN_CALL t_pool_forget(uint32_t w, KilnEntity e) { return shadow::t_pool_forget(w, e); }
KilnResult KILN_CALL t_pool_client_set(const KilnSkillsClientPool* pools, uint32_t count, int32_t discount) {
    return shadow::t_pool_client_set(pools, count, discount);
}
uint64_t KILN_CALL t_pool_seq() { return shadow::t_pool_seq(); }
KilnResult KILN_CALL t_hovered_node(uint32_t* out_node, int64_t* out_age_ms) {
    return look::hovered_node(out_node, out_age_ms);
}
KilnResult KILN_CALL t_pool_discount(uint32_t w, KilnEntity e, int32_t* out) {
    return shadow::t_pool_discount(w, e, out);
}
KilnResult KILN_CALL t_pool_client_nodes(const KilnSkillsClientNodePool* nodes, uint32_t count) {
    return shadow::t_pool_client_nodes(nodes, count);
}

// A node of the game's tree: its price (SkillNodeById + F::cost, the u16 the unlock handler compares; S 0xbbcd9), its
// max level and its levelIndex (the byte PointsSpent reads, S 0x922367).
bool native_cost(uint32_t id, void* tree, shadow::NativeNode* out) {
    if (!g_node_by_id_ok || !tree) return false;
    bool fault = false;
    const uint8_t* n = g_node(id, tree, &fault);
    return n && !fault && g_read(n + F::cost, &out->cost, 2) && g_read(n + F::max_level, &out->max, 1) &&
           g_read(n + F::level_index, &out->level_index, 1);
}

const KilnSkillsApi kTable = {
    {sizeof(KilnSkillsApi), KILN_SKILLS_VERSION}, &t_status, &t_define, &t_undefine_owner, &t_definitions, &t_tree,
    &t_simulate, &t_strips, &t_resource, &t_shadow_on, &t_shadow_nodes, &t_shadow_get, &t_shadow_set, &t_shadow_changes,
    &t_spent, &t_is_unlocked, &t_game_request, &t_shadow_scope, &t_shadow_level, &t_shadow_reset, &t_shadow_linked,
    &t_cost_set, &t_cost_paid, &t_cost_paid_set, &t_cost_discount, &t_cost_client, &t_cost_seq, &t_cost_wait, &t_cost_forget,
    &t_cost_unlock, &t_disconnected_native, &t_bridge_state, &t_base_tree, &t_set_prepare_callback,
    &t_set_unlock_guard, &t_unlock_refusals, &t_last_unlock_refusal, &t_unlock_force_scope,
    &t_pool_define, &t_pool_remove, &t_pool_set_node, &t_pool_node_of, &t_pool_set_total, &t_pool_spent,
    &t_pool_paid, &t_pool_paid_set, &t_pool_wait, &t_pool_forget, &t_pool_client_set, &t_pool_seq, &t_hovered_node,
    &t_pool_discount, &t_pool_client_nodes,
};

// ------------------------------------------------------------------------------------------------ ticks ---------

void KILN_CALL on_pre(const KilnTickInfo* tick, void*) {
    g_step.store(tick->step);
    shadow::pre_server();
    std::vector<StripPending> todo;
    std::vector<uintptr_t> notices;
    std::vector<std::pair<uintptr_t, int>> trimmed;
    {
        std::lock_guard lock(g_strip_mu);
        todo.swap(g_strip_pending);
        notices.swap(g_reset_notice_pending);
        trimmed.swap(g_trim_notice_pending);
    }
    if ((todo.empty() && notices.empty() && trimmed.empty()) || !W) return;
    KilnEntity players[64];
    uint32_t n = 0;
    if (W->find(H_PLAYERSTATE, players, 64, &n) != KILN_OK) n = std::min<uint32_t>(n, 64);
    for (uintptr_t comp : notices) {
        for (uint32_t i = 0; i < n && i < 64; ++i) {
            uint32_t sz = 0;
            if (reinterpret_cast<uintptr_t>(W->component(players[i], H_UNLOCKED, &sz)) == comp) {
                shadow::record_login_reset_notice_entity(players[i]);
                break;
            }
        }
    }
    for (const auto& [comp, given] : trimmed) {
        for (uint32_t i = 0; i < n && i < 64; ++i) {
            uint32_t sz = 0;
            if (reinterpret_cast<uintptr_t>(W->component(players[i], H_UNLOCKED, &sz)) == comp) {
                shadow::record_login_trim_notice_entity(players[i], given);
                break;
            }
        }
    }
    for (auto& p : todo) {
        KilnEntity who = 0;
        for (uint32_t i = 0; i < n && i < 64; ++i) {
            uint32_t sz = 0;
            if (reinterpret_cast<uintptr_t>(W->component(players[i], H_UNLOCKED, &sz)) == p.comp) who = players[i];
        }
        KilnSkillsStrip s{};
        {
            std::lock_guard lock(g_strip_mu);
            if (KilnSkillsStrip* r = g_strips.find(p.seq)) r->entity = who, s = *r;
        }
        std::string ids;
        for (uint32_t k = 0; k < s.count && k < 16; ++k) ids += (k ? ", " : "") + hex32(s.ids[k]) + " L" + std::to_string(s.levels[k] >> 5);
        if (p.trimmed)
            SI("player entity %u joined with a skill tree over its points: %s (levels given back) are taken out so the game's "
               "check passes; the rest of the tree stays (as it was: %s)",
               who, ids.c_str(), p.copy.c_str());
        else if (p.repair)
            SI("player entity %u joined with a tree the game's join check would reset whole (saved under other edits of the skill tree: "
               "a mod's that changed or is gone): %s (levels taken back) are taken out so it passes; their points are free again, the "
               "rest of the tree stays",
               who, ids.c_str());
        else
            SI("player entity %u joined with %u skill node(s) the tree does not know (a mod that is gone?): %s; removed "
               "before the game's check (their points are free again; the rest of the tree stays)",
               who, s.count, ids.c_str());
    }
}

void KILN_CALL on_client_pre(const KilnTickInfo*, void*) { shadow::pre_client(); }

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->event != KILN_WORLD_STOPPING) return;
    if (ev->kind == KILN_WORLD_SERVER) shadow::server_world_stopping();
    if (ev->kind == KILN_WORLD_SERVER) {
        std::lock_guard lock(g_trim_mu);
        g_trim.clear();
    }
    if (ev->kind == KILN_WORLD_CLIENT) shadow::client_world_stopping();
    const uintptr_t T = g_api->singleton(ev->world, kstr("g38_skilltree::SkillTree"));
    std::lock_guard lock(g_mu);
    const size_t before = g_live.size();
    g_live.erase(std::remove_if(g_live.begin(), g_live.end(),
                                [&](const LiveTree& t) { return (T && t.tree == T) || (!T && t.kind == ev->kind); }),
                 g_live.end());
    if (g_live.size() != before && g_dirty)
        SI("a world with a skill tree stopped; changed definitions are built for the next world");
}

bool cst(const char* n, int64_t* out) { return g_api->constant(kstr(n), out) == KILN_OK; }

// A boot generation (chapter 08): the definitions on_ready reads without a boot profile are read here, after OnBoot, before the game's
// entry point; the tree is built from them when the game loads it (hk_tree_load). destroy takes them out again.
struct BootPlan {
    std::vector<KilnOwner> owners;
};
void KILN_CALL destroy_boot(const void* p) {
    const auto* plan = static_cast<const BootPlan*>(p);
    {
        std::lock_guard lock(g_mu);
        const std::set<KilnOwner> mine(plan->owners.begin(), plan->owners.end());
        std::erase_if(g_defs, [&](const std::unique_ptr<Def>& d) { return mine.count(d->owner) != 0; });
        std::erase_if(g_edits, [&](const std::unique_ptr<EditDef>& e) { return mine.count(e->owner) != 0; });
        std::erase_if(g_labels, [&](const LabelEntry& x) { return mine.count(x.owner) != 0; });  // kiln#283
        push_labels_locked();
        push_pools_locked();
        std::erase_if(g_mod_owner, [&](const auto& kv) { return mine.count(kv.second) != 0; });
        g_code_json.clear();
        g_dirty = true;
        g_late.reset();
    }
    for (const KilnOwner o : plan->owners)
        if (A) A->revert_owner(o);  // the nodes' icons
    SI("the boot generation's prepared game-tree definitions are dropped (%zu owner(s))", plan->owners.size());
    delete plan;
}
KilnResult KILN_CALL prepare_boot(void*, const KilnBootPrepareInputV1* in, KilnBootPreparedV1* out, KilnBootIssueV1* issue) {
    const kiln::boot::Input input = kiln::boot::parse(in);
    if (!input.ok) return kiln::boot::refuse(out, issue, "", "", "", "kiln.skills: the boot envelope is not JSON");
    auto* plan = new BootPlan;
    {
        std::lock_guard lock(g_mu);
        g_late.reset(input.required);
    }
    try {
        load_boot_definitions(&input, &plan->owners);
    } catch (const kiln::boot::Refusal& r) {
        destroy_boot(plan);  // what was read before the refusal goes with it
        return kiln::boot::refuse(out, issue, r.mod, r.kind, r.key, r.what());
    }
    size_t n;
    {
        std::lock_guard lock(g_mu);
        n = g_defs.size();
    }
    SI("boot generation %llu prepared: %zu game-tree definition(s)", static_cast<unsigned long long>(input.generation), n);
    return kiln::boot::prepared(out, plan, &destroy_boot);
}

void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    A = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), 1));
    W = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    P = static_cast<const KilnPlayersApi*>(g_api->service(kstr(KILN_PLAYERS_SERVICE), KILN_PLAYERS_VERSION));
    if (W) {
        H_UNLOCKED = W->component_hash(kstr("UnlockedSkillNodes"));
        H_PLAYERSTATE = W->component_hash(kstr("PlayerState"));
    }
    if (HMODULE m = GetModuleHandleW(L"kiln-content.dll"))
        g_set_texts = reinterpret_cast<SetTextsFn>(GetProcAddress(m, "kc_nc_set_texts"));
    if (!g_set_texts)
        set_reason("node texts: kiln-content.dll does not export kc_nc_set_texts (new nodes show their like node's texts)");
    if (!A || A->header.size < sizeof(KilnAssetsApi)) {
        g_load_on = false;
        set_reason("kiln.assets is unavailable: the game's tree cannot be expanded");
    }
    shadow::ready();
    client_view::ready();
    canvas::ready();
    page_overflow::ready();
    look::ready(g_set_texts && g_load_on && g_api->feature(kstr("content.loca")));
    if (g_api->side() == KILN_SIDE_CLIENT && shadow::level()) {
        KilnHandle h = 0;
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    }
    if (kiln::boot::collect(g_api, g_owner, "skills", &prepare_boot, nullptr)) {
        SI("boot profile: the game-tree definitions are read with the boot generation");
    } else {
        load_boot_definitions();
    }
    size_t n;
    {
        std::lock_guard lock(g_mu);
        n = g_defs.size();
    }
    SI("ready: tree expansion %s, login guard %s, game functions %s, node texts %s, shadow table %s; %zu game-tree "
       "definition(s) at boot",
       g_load_on ? "on" : "OFF", g_guard_on ? "on" : "OFF", g_fns_on ? "on" : "OFF", g_set_texts ? "on" : "off (like-node texts)",
       shadow::level() == 2 ? "on (+ screen)" : shadow::level() == 1 ? "on" : ("OFF: " + shadow::why_off()).c_str(), n);
    const auto R = request_layout();
    if (R->input_why.empty())
        SI("game requests (GameTree.GameRequest unlock/unlearn/reset; clientless entities only): PlayerInput %u B, unlockSkillAction skillId +0x%x, "
           "unlearnSkill +0x%x, resetAllSkills +0x%x, version +0x%x (this build's reflection%s)",
           R->input.size, R->input.skill_id, R->input.unlearn, R->input.reset_all, R->input.version,
           g_handler_captured ? "; the game's input handler reads skillId there too" : "; the input handler's read not captured");
    else
        SW("game requests (GameTree.GameRequest unlock/unlearn/reset) are off on this build: %s", R->input_why.c_str());
    const std::pair<const char*, const std::string*> lab[] = {{"UnlockedSkillNodes (ops 3, 6, 7)", &R->unlocked_why},
                                                               {"PerkContainerNew (op 4)", &R->perks_why},
                                                               {"hotbar slot (op 5)", &R->hotbar_why},
                                                               {"equipment slots (op 8)", &R->equip_why}};
    for (const auto& [what, why] : lab)
        if (!why->empty()) SI("test-only game request %s is off on this build: %s", what, why->c_str());
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < sizeof(KilnApi)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, &owner_retiring);
    gf::bind_from(api);
    info->id = kstr(KILN_SKILLS_SERVICE);
    info->version = KilnStr{"1", 1};
    info->on_ready = &on_ready;
    info->on_unload = [](void*) {
        kiln::retire::shut_down();
        look::shutdown_labels();
        purchase_burst::shutdown();  // KR-G3ZC: Kiln's two bytes back while they still read what Kiln wrote
    };
    int64_t v = 0;
    if (cst("skills/tree.data", &v)) L.data = v;
    if (cst("skills/tree.guid", &v)) L.guid = v;
    if (cst("skills/tree.node_map", &v)) L.node_map = v;
    if (cst("skills/tree.link_map", &v)) L.link_map = v;
    if (cst("skills/tree.index_map", &v)) L.index_map = v;
    if (cst("skills/tree.ids", &v)) L.ids = v;
    if (cst("skills/tree.roots", &v)) L.roots = v;
    if (cst("skills/login.tree", &v)) L.login_tree = v;
    if (cst("skills/login.unlocked", &v)) L.login_unlocked = v;
    if (cst("skills/login.ui", &v)) L.login_ui = v;
    if (cst("skills/input.unlock", &v)) g_handler_captured = true, g_handler_unlock = v;  // checked against the reflection
    g_node_by_id_ok = gf::skills::nodeById::is_resolved();
    const bool fns = api->feature(kstr("skills.functions")) && g_node_by_id_ok &&
                     gf::skills::nodeSet::is_resolved() && gf::skills::reachable::is_resolved() &&
                     gf::skills::uiRebuild::is_resolved() && gf::skills::treeConnected::is_resolved() &&
                     gf::skills::levelsValid::is_resolved() && gf::skills::pointsSpent::is_resolved();
    g_fns_on = fns;
    if (!fns) set_reason("feature skills.functions is off on this build (diagnostics off)");
    if (api->feature(kstr("skills.tree_load")) && gf::skills::treeLoad::is_resolved()) {
        auto sub_a = gf::skills::treeLoad::after(owner, &on_tree_load_after, 0, 0, "skills/TreeLoad");
        auto sub_b = sub_a.ok() ? gf::skills::treeLoad::before(owner, &on_tree_load_before, 0, 0, "skills/TreeLoad")
                                : gf::Subscription{};
        if (sub_a.ok() && sub_b.ok()) {
            (void)sub_a.detach();
            (void)sub_b.detach();
            g_load_on = true;
        } else {
            sub_b.reset();
            sub_a.reset();
            set_reason("the skill-tree loader hook did not install");
        }
    } else {
        set_reason("feature skills.tree_load is off on this build: the game's tree cannot be expanded");
    }
    if (api->feature(kstr("skills.login_guard")) && gf::skills::loginCheck::is_resolved() && g_node_by_id_ok &&
        gf::skills::writeAccess::is_resolved()) {
        auto sub_a = gf::skills::loginCheck::after(owner, &on_login_after, 0, 0, "skills/LoginCheck");
        auto sub_b = sub_a.ok() ? gf::skills::loginCheck::before(owner, &on_login_before, 0, 0, "skills/LoginCheck")
                                : gf::Subscription{};
        if (sub_a.ok() && sub_b.ok()) {
            (void)sub_a.detach();
            (void)sub_b.detach();
            g_guard_on = true;
        } else {
            sub_b.reset();
            sub_a.reset();
            set_reason("the login-check hook did not install");
        }
    } else {
        set_reason("feature skills.login_guard is off on this build: unknown saved nodes reset the tree (the game's way)");
    }
    shadow::init(api, owner);
    shadow::set_native_cost(&native_cost);
    shadow::set_pool_active_cb(&look::set_hover_track);
    client_view::init(api, owner);  // kiln.skills.client (0.2.0-dev.31.13): the local player's tree as the client holds it
    canvas::init(api, owner);  // kiln.skills.canvas (0.2.0-dev.32.14): the game's skill-tree page and its view's glide
    page_overflow::init(api, owner);  // kiln#274: expands the SKILLS page past its 256-node inline cap on clients
    look::init(api, owner);  // kiln#283, kiln#289: the SKILLS page's labels, node/link colours and level-scaled descriptions on clients
    purchase_burst::init(api, owner);  // KR-G3ZC: the SKILLS page's purchase highlight drawn on the node bought
    KilnHandle h = 0;
    api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h);
    api->subscribe_world(owner, &on_world, nullptr, &h);
    const KilnResult rc = api->register_service(owner, kstr(KILN_SKILLS_SERVICE), &kTable);
    if (rc != KILN_OK) look::shutdown_labels();  // a failed registration gets no on_unload
    return rc;
}
