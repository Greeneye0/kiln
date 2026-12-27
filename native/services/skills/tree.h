// SPDX-License-Identifier: MIT
// kiln.skills: definitions of game-tree nodes and the builder of the expanded keen::SkillTreeResource (no game calls:
// pure byte work on a copy of the game's resource, so it is the same on the server and on every client).
#pragma once
#include <cstddef>
#include <cstdint>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "kiln_skills.h"
#include "nlohmann/json.hpp"

namespace kiln::skills {
using json = nlohmann::json;

uint32_t fnv1a(const void* p, size_t n, uint32_t h = 0x811c9dc5u);
bool guid_parse(const std::string& s, uint8_t out[16]);  // .NET Guid.ToByteArray() order (the game's)
std::string guid_str(const uint8_t g[16]);
std::string hex32(uint32_t v);

// keen::SkillTreeNode (140 B) and keen::SkillTreeNodeLink (16 B), from the game's reflection.
constexpr size_t kNode = 0x8c, kLink = 0x10;
namespace F {
constexpr size_t id = 0x00, pos = 0x04, name = 0x0c, desc = 0x10, perlvl = 0x14, ability_ref = 0x18, ability_id = 0x28,
                 icon_in = 0x2c, icon_act = 0x3c, impact = 0x4c, ui = 0x5c, cfg_simple = 0x64, cfg_scaled = 0x6c,
                 in = 0x74, out = 0x7c, cost = 0x84, type = 0x86, cls = 0x87, max_level = 0x88, level_index = 0x89;
constexpr size_t kBlobArrays[5] = {ui, cfg_simple, cfg_scaled, in, out};
}  // namespace F

// keen::SkillNodeType / keen::ClassType
enum : uint8_t { kRoot = 0, kAttribute = 1, kActive = 2, kPassive = 3 };

// Config payloads (BlobVariant<ImpactConfig>, docs/re/abilities.md): the config id at +0x24, the value at +0x4c. Number kinds
// (Float, Sint32, Uint32, Bool: size 0x50) and the GUID kinds kiln.skills writes (size 0x5c, a 16-byte GUID at +0x4c, .NET byte
// order): AttributeReference (the attribute nodes' 0x36f0ee47) and BuffType/TemplateReference.
constexpr uint32_t kCfgAttributeRef = 0xffdb7ac7u, kCfgTemplateRef = 0x893d42c6u;
// The game's attribute-node program (937e39f4-4863-490c-96a4-b7b9b385d0ed: applyAttributeValue(Attribute := 0x36f0ee47,
// Value := 0x0a0c87e7)) and its two configs: the shorthand "attribute" / "amount" (TalentAttributes in Kiln.Skills).
constexpr uint32_t kConfigAttribute = 0x36f0ee47u, kConfigAmount = 0x0a0c87e7u;
extern const uint8_t kAttributeProgram[16];

struct TooltipValue {
    double per_level;
    bool percent;
};

struct NodeIcon {
    uint8_t guid[16] = {};
    std::string file;
    bool given = false;  // a missing inactive PNG still requests the donor's inactive picture
    bool ready = false;
    bool registered = false;
    void check_cache(int32_t state);
};

struct NodeDef {
    uint8_t guid[16] = {};
    uint32_t id = 0;
    std::string name;
    // -1 = the like node's (else PassiveSkill). kRoot (kiln#355): a mod's root, a section's start like the game's twelve: never
    // taken (the game keeps roots out of a character's list), cost 0, no levels, no effect that runs. Always a shadow node (Kiln's
    // Reachable answers false for it, so the game's unlock never stores it) with its own link lists empty in the resource (the
    // game's root walk follows a root's lists with no bound on the other end's index).
    int type = -1;
    int cls = -1;      // -1 = the like node's (else Neutral)
    int cost = 1;
    int max_level = -1;  // -1 = the like node's (0 without one)
    bool has_pos = false;
    float x = 0, y = 0;
    std::string near_ref;
    float dx = 140, dy = 0;
    bool has_offset = false;
    std::vector<std::string> from, to;
    bool bidirectional = false;
    std::string like;
    bool has_program = false;
    uint8_t program[16] = {};
    std::vector<std::pair<uint32_t, double>> configs, scales;
    NodeIcon icon, icon_inactive;
    json texts;              // {"en": {"name", "description", "perLevel"}, ...} or null
    std::vector<TooltipValue> tooltip_values;  // kiln#289, %k in the mod's texts only
    bool has_ability = false;
    uint8_t ability[16] = {};
    // kiln#236: GUID configs ({"0x<configId>": "<guid>"}, e.g. an attribute node's AttributeReference 0x36f0ee47)
    std::vector<std::pair<uint32_t, std::vector<uint8_t>>> refs;
    // kiln#236: "attribute" (GUID) without "like" / "program": the effect is the game's attribute-node program with that
    // attribute (refs 0x36f0ee47) and "amount" (configs 0x0a0c87e7), copied from a game node that has both
    bool attribute_effect = false;
    // kiln#236: a mod section's start: needs no link (Kiln's Reachable answers for it as the game does for a root). Always a
    // shadow node, so it needs the shadow table; never a Root in the resource (the game's root walk has no index bound).
    bool entry = false;
    // kiln#283: "color": the node's glow and hover-card colour on the SKILLS page (look_logic.h NodeColor; client look only,
    // never in the resource). An entry node's colour is its section's.
    json color;
    json link_color;  // incoming links only, on the SKILLS page
    // kiln#393: named point pool that pays for this node instead of vanilla skill points (empty = game skill points).
    std::string pool;
};

enum DefState { kDefined = 0, kInTree = 1, kError = 2, kOrphaned = 3, kPending = 4 };

struct Def {
    NodeDef node;
    KilnOwner owner = 0;
    std::string owner_id;   // mod id when known
    std::string source;     // file or "code"
    int state = kDefined;
    std::string error;
    int index = -1;         // tree index in the last build
    int level_index = -1;
    bool shadow = false;    // state lives in Kiln's shadow table, including for entries below index 256
    uint32_t tag[3] = {};   // name / description / perLevel LocaTagIds used
    uint8_t built_max_level = 0;  // includes the default taken from a like node
};

// Parses one node object. why = the reason when false.
bool parse_node(const json& j, NodeDef* d, std::string* why);

// dev.32 G6b: a link between two nodes the tree has (the skills registry's links between game nodes), from -> to, as a new
// node's "from": Reachable walks it both ways. Built into the tree with the nodes, as one more link in `from`'s outgoingLinks and
// `to`'s incomingLinks; a pair the tree links already (either way) stays as it is. <node> as in NodeDef's from / to.
struct LinkDef {
    std::string from, to;
    KilnOwner owner = 0;
    std::string owner_id;   // mod id when known
    int state = kDefined;   // kInTree (or linked already), kError, kOrphaned
    std::string error;
};

// kiln#236: an edit of a node of the game's own tree, in place (skills/*.json "gameTree": {"edits": [...]}, GameTree.Edit). Every
// field is optional; edits of one node from several mods apply in mod-id order (then definition order), a later one's field
// winning. The node's bytes are changed in Kiln's copy of the node array; the game's own bytes never change.
struct EditDef {
    uint32_t node = 0;  // the game node's id
    bool has_pos = false, has_move = false;
    float x = 0, y = 0, dx = 0, dy = 0;  // "position": absolute; "move": by
    int cost = -1, max_level = -1, type = -1, cls = -1;
    std::string like;  // the effect (program, configs, tooltip values, icon, texts) of another node
    bool has_program = false;
    uint8_t program[16] = {};
    std::vector<std::pair<uint32_t, double>> configs, scales;
    std::vector<std::pair<uint32_t, std::vector<uint8_t>>> refs;
    bool attribute_effect = false;
    json texts;  // own texts (or null)
    NodeIcon icon, icon_inactive;
    int ability = -1;       // -1 unchanged, 0 none, 1 `ability_guid`
    uint8_t ability_guid[16] = {};
    bool has_links = false;  // "links": the node's game links become exactly these (from each of them to the node)
    std::vector<std::string> links, add_links, remove_links;
    int hidden = -1;  // -1 unchanged, 1 hidden (left out of the tree), 0 shown again (a later mod's edit)
    json color;       // kiln#283: the node's colour on the SKILLS page (look only: an edit with nothing else edits nothing)
    json link_color;  // same, independently for links leading to the node
    bool has_pool = false;
    std::string pool;  // kiln#393: named point pool for this game node ("" clears back to vanilla skill points)
    // the service's
    KilnOwner owner = 0;
    std::string owner_id;
    std::string source;
    size_t seq = 0;  // definition order (the order edits of one mod apply in)
    int state = 0;   // DefState
    std::string error;
    std::vector<std::string> notes;  // fields refused, and fields another mod's later edit replaced
    uint32_t tag[3] = {};            // LocaTagIds of its texts when they are the node's (in-tree)
};

// Parses one edit object. why = the reason when false.
bool parse_edit(const json& j, EditDef* d, std::string* why);
// The GUID an edit of game node `node` uses for its own text tags and icon (deterministic: every process agrees).
void edit_guid(uint32_t node, uint8_t out[16]);

// What the shadow hooks need for a section entry, a node hanging only on shadow nodes or one past the native caps.
struct ShadowNode {
    uint32_t id = 0;
    uint16_t cost = 0;
    uint8_t max_level = 0;
    uint32_t index = 0;
    std::vector<std::pair<uint32_t, bool>> from;  // incoming link sources (id, is a root): unlocked or root -> reachable
    std::vector<uint32_t> to;                     // outgoing link targets: unlocked -> reachable
    // kiln#355: a mod's root. Never taken (Reachable false, NodeSet refused, never in the table); its neighbours count it as a
    // root (reachable from the start), and a game node linked with it is a bridge (kiln#323 rules) from an always-learned node.
    bool root = false;
};

// kiln#236: a native node of the built tree as the game's join check sees it (save_repair.h): its links' other ends.
struct RepairNode {
    uint32_t id = 0;
    uint8_t type = 0, max_level = 0;
    uint32_t index = 0;  // tree index (< 256 for native nodes: bit in PlayerSkillsUi.skillUnlockMasks)
    std::vector<uint32_t> links;
};

struct Built {
    std::vector<uint8_t> bytes;
    std::vector<ShadowNode> shadow;
    uint32_t vanilla_nodes = 0, vanilla_links = 0, level_max = 0;
    uint32_t nodes = 0, links = 0, added_nodes = 0, added_links = 0, free_levels = 0, shadow_nodes = 0;
    // kiln#236: edits of game nodes
    uint32_t edited_nodes = 0, hidden_nodes = 0, removed_links = 0;
    std::set<uint32_t> edited;                  // game nodes an edit changed (hidden ones too)
    std::vector<std::pair<uint32_t, json>> edit_texts;  // node id -> the texts its edits give it (their tags: edit_guid)
    // the tree has edits that can make a saved tree invalid (hidden nodes, links taken away, maxLevel or type changed). The login
    // guard repairs every joining character's list against `graph` (the native nodes of `bytes`) before the game's check, edits or
    // not: a save made under edits that are gone (a mod removed) is repaired the same way.
    bool repair = false;
    std::vector<RepairNode> graph;
    std::vector<std::string> problems;  // warnings and per-definition errors (also set on the defs)
    bool ok = false;                     // the vanilla resource parsed

    // kiln#355: the tree's Root nodes, the game's kept ones (`graph`) and mods' (shadow nodes), for the page's 32-root note. Read it
    // before `graph` is moved out.
    uint32_t roots() const {
        uint32_t n = 0;
        for (const RepairNode& r : graph) n += r.type == kRoot ? 1u : 0u;
        for (const ShadowNode& s : shadow) n += s.root ? 1u : 0u;
        return n;
    }

    // Status and the startup log count native unlock slots. Page occupancy uses nodes directly.
    uint32_t free_native_slots() const {
        if (!nodes || shadow_nodes > nodes) return 0;
        const uint32_t used = nodes - shadow_nodes;
        return used < KILN_SKILLS_NODE_CAP ? KILN_SKILLS_NODE_CAP - used : 0;
    }
};

// Derived ids (deterministic from the node GUID): LocaTag ids for name / description / perLevel, link ids, icon GUID.
uint32_t text_tag(const uint8_t guid[16], int slot);
void icon_guid(const uint8_t guid[16], uint8_t out[16], bool inactive = false);

// Builds the expanded resource from the game's bytes and the live definitions (state kDefined / kInTree). Sets each
// definition's state, index, level index and error. force_copy: rebuild the node and link arrays even with no
// additions (the round-trip test of the copy path).
// texts_ok: the service can hand node texts to the game's loca (else new nodes use their like node's texts).
// shadow_ok: the shadow hooks can store entries, their dependent nodes and nodes beyond the native caps
// (256 nodes, 100 level slots). Without the hooks such definitions are refused.
constexpr uint32_t kMaxNodes = 4096;
// links (optional): the link definitions (state kDefined / kInTree; each gets its state and error).
// edits (optional, kiln#236): edits of game nodes (state kDefined / kInTree; each gets its state, error and notes).
Built build(const uint8_t* v, size_t len, std::vector<Def*>& defs, bool force_copy = false, bool texts_ok = true,
            bool shadow_ok = false, const std::vector<LinkDef*>* links = nullptr, const std::vector<EditDef*>* edits = nullptr);

// Parses `n` back and compares it with the game's `v`: every game node's fields and sub-arrays (by id), every game link, and
// the added nodes' sub-arrays and links. `edited` (kiln#236, Built::edited): game nodes an edit changed or hid, whose fields,
// presence and links may differ. JSON {"ok", "nodes", "links", "added", "problems": [...]}.
json verify(const uint8_t* v, size_t vlen, const uint8_t* n, size_t nlen, const std::set<uint32_t>* edited = nullptr);

// Summary of a resource: {"nodes", "links", "levelMax", "ids": [...]} (for logs and tests).
json summary(const uint8_t* p, size_t len);

// kiln#389: typed snapshot of a SkillTreeResource: {"nodes":[...],"links":[...],"roots":[...]}.
json base_tree_snapshot(const uint8_t* p, size_t len);

// kiln#236: the nodes of a resource as the game's join check walks them (save_repair.h): every node but the `shadow` ones (Kiln
// answers for those), with its links' other ends (outgoing, then incoming, as the game's walk). Empty when `p` does not parse.
std::vector<RepairNode> native_graph(const uint8_t* p, size_t len, const std::set<uint32_t>* shadow = nullptr);

// kiln#236: what a world's unlock masks and level bytes depend on: every node's id in index order with its maxLevel and levelIndex
// (shadow nodes by id only: their state is Kiln's). A Kiln client and its server must agree (the net handshake's
// "kiln.skilltree"). FNV-1a 64 as 16 hex digits; "" when `p` does not parse.
std::string layout_digest(const uint8_t* p, size_t len, const std::set<uint32_t>* shadow = nullptr);

// kiln#236: why a client without Kiln (its own copy of the game's tree `v`) would read the server's masks and level bytes of `n`
// on other nodes: a native node at another index than the game's (a hidden node before it), a native node past the game's, or a
// level slot of the game's that another node uses now. "" when it reads them right (edits that keep the indices: places, costs,
// links, effects, texts). Shadow nodes have no mask bit and do not count.
std::string vanilla_mismatch(const uint8_t* v, size_t vlen, const uint8_t* n, size_t nlen, const std::set<uint32_t>* shadow = nullptr);

}  // namespace kiln::skills
