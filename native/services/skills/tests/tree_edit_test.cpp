// SPDX-License-Identifier: MIT
// kiln.skills (kiln#236): edits of the game's own nodes, mod sections (entry nodes), GUID configs and the login guard's save
// repair, on a made-up resource of six game nodes:
//
//   R (root) -> A (attribute node, 3 levels, levelIndex 0, AttributeReference + amount configs) -> B -> C
//   R -> D,  R2 (root) -> E
//
// tree_edit_test.sh builds and runs it on the host (tree.cpp, save_repair.h).
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <vector>

#include "canvas_logic.h"
#include "save_repair.h"
#include "services/kiln_assets.h"
#include "tree.h"
#include "tooltip_values.h"
#include "game_functions/skills.g.h"

using namespace kiln::skills;

namespace {
int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}
uint32_t r32(const std::vector<uint8_t>& b, size_t at) {
    uint32_t v = 0;
    std::memcpy(&v, b.data() + at, 4);
    return v;
}
void w32(std::vector<uint8_t>& b, size_t at, uint32_t v) { std::memcpy(b.data() + at, &v, 4); }
void blob(std::vector<uint8_t>& b, size_t field, size_t at, uint32_t n) {
    w32(b, field, static_cast<uint32_t>(static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(field)))), w32(b, field + 4, n);
}
constexpr uint32_t R = 0x10, A = 0x20, B = 0x30, C = 0x40, D = 0x50, R2 = 0x60, E = 0x70;
constexpr uint32_t L_RA = 0x100, L_AB = 0x200, L_BC = 0x300, L_RD = 0x400, L_R2E = 0x500;
const uint8_t kInt[16] = {0x2d, 0x85, 0x09, 0x26, 0x81, 0xa2, 0x76, 0x41, 0x80, 0x4e, 0xb2, 0xdc, 0x4b, 0x8e, 0xb8, 0xe8};  // Intelligence
const char* kStrength = "64810163-59a0-4b55-82b9-5bb6290b22d7";

struct Res {
    std::vector<uint8_t> b;
    size_t nodes = 16;
};
// header | 7 nodes | 5 links | link lists | A's two configs
Res resource() {
    Res r;
    const uint32_t ids[7] = {R, A, B, C, D, R2, E};
    const size_t nodes = 16, links = nodes + 7 * kNode, lists = links + 5 * kLink, cfg = lists + 10 * 4;
    std::vector<uint8_t>& b = r.b;
    b.assign(cfg + 2 * 12 + 0x50 + 0x5c + 8, 0);
    blob(b, 0, nodes, 7), blob(b, 8, links, 5);
    for (int i = 0; i < 7; ++i) {
        const size_t n = nodes + i * kNode;
        w32(b, n + F::id, ids[i]);
        b[n + F::type] = ids[i] == R || ids[i] == R2 ? kRoot : kPassive;
        b[n + F::cls] = 3;
        const float x = 100.0f * static_cast<float>(i), y = 50.0f;
        std::memcpy(b.data() + n + F::pos, &x, 4), std::memcpy(b.data() + n + F::pos + 4, &y, 4);
        const uint16_t cost = ids[i] == R || ids[i] == R2 ? 0 : 1;
        std::memcpy(b.data() + n + F::cost, &cost, 2);
    }
    const size_t a = nodes + 1 * kNode;
    b[a + F::type] = kAttribute, b[a + F::max_level] = 3, b[a + F::level_index] = 0;
    std::memcpy(b.data() + a + F::impact, kAttributeProgram, 16);
    const uint32_t ls[5][3] = {{L_RA, R, A}, {L_AB, A, B}, {L_BC, B, C}, {L_RD, R, D}, {L_R2E, R2, E}};
    for (int k = 0; k < 5; ++k) w32(b, links + k * kLink, ls[k][0]), w32(b, links + k * kLink + 4, ls[k][1]), w32(b, links + k * kLink + 8, ls[k][2]);
    // lists: R.out {RA, RD}, A.in {RA}, A.out {AB}, B.in {AB}, B.out {BC}, C.in {BC}, D.in {RD}, R2.out {R2E}, E.in {R2E}
    size_t at = lists;
    auto list = [&](int node, size_t f, std::vector<uint32_t> v) {
        for (size_t k = 0; k < v.size(); ++k) w32(b, at + k * 4, v[k]);
        blob(b, nodes + node * kNode + f, at, static_cast<uint32_t>(v.size()));
        at += v.size() * 4;
    };
    list(0, F::out, {L_RA, L_RD}), list(1, F::in, {L_RA}), list(1, F::out, {L_AB}), list(2, F::in, {L_AB}), list(2, F::out, {L_BC});
    list(3, F::in, {L_BC}), list(4, F::in, {L_RD}), list(5, F::out, {L_R2E}), list(6, F::in, {L_R2E});
    // A's configs: Sint32 amount 1 (0x50), AttributeReference Intelligence (0x5c)
    const size_t h = cfg, p1 = cfg + 24, p2 = p1 + 0x50;
    w32(b, h, 0x7319886bu), w32(b, h + 4, static_cast<uint32_t>(p1 - (h + 4))), w32(b, h + 8, 0x50);
    w32(b, h + 12, kCfgAttributeRef), w32(b, h + 16, static_cast<uint32_t>(p2 - (h + 16))), w32(b, h + 20, 0x5c);
    w32(b, p1 + 0x24, kConfigAmount), w32(b, p1 + 0x4c, 1);
    w32(b, p2 + 0x24, kConfigAttribute), std::memcpy(b.data() + p2 + 0x4c, kInt, 16);
    blob(b, a + F::cfg_simple, h, 2);
    return r;
}

// a node of a built resource: its offset (0 when not there)
size_t node_off(const std::vector<uint8_t>& b, uint32_t id, int* index = nullptr) {
    const size_t nodes = static_cast<size_t>(static_cast<int32_t>(r32(b, 0)));
    for (uint32_t i = 0; i < r32(b, 4); ++i)
        if (r32(b, nodes + i * kNode) == id) {
            if (index) *index = static_cast<int>(i);
            return nodes + i * kNode;
        }
    return 0;
}
std::vector<uint32_t> list_of(const std::vector<uint8_t>& b, uint32_t id, size_t field) {
    const size_t n = node_off(b, id);
    std::vector<uint32_t> out;
    if (!n) return out;
    const int32_t rel = static_cast<int32_t>(r32(b, n + field));
    for (uint32_t k = 0; k < r32(b, n + field + 4); ++k) out.push_back(r32(b, n + field + rel + k * 4));
    return out;
}
std::vector<uint32_t> link_ids(const std::vector<uint8_t>& b) {
    const size_t links = 8 + static_cast<size_t>(static_cast<int32_t>(r32(b, 8)));
    std::vector<uint32_t> out;
    for (uint32_t i = 0; i < r32(b, 12); ++i) out.push_back(r32(b, links + i * kLink));
    return out;
}
// the GUID value of config `cid` of a node (empty when it has none)
std::vector<uint8_t> ref_of(const std::vector<uint8_t>& b, uint32_t id, uint32_t cid, uint32_t* number = nullptr) {
    const size_t n = node_off(b, id);
    const int32_t rel = static_cast<int32_t>(r32(b, n + F::cfg_simple));
    const uint32_t cnt = r32(b, n + F::cfg_simple + 4);
    const size_t h = n + F::cfg_simple + rel;
    for (uint32_t k = 0; k < cnt; ++k) {
        const size_t pay = h + k * 12 + 4 + static_cast<int32_t>(r32(b, h + k * 12 + 4));
        if (r32(b, pay + 0x24) != cid) continue;
        if (number) *number = r32(b, pay + 0x4c);
        return std::vector<uint8_t>(b.begin() + pay + 0x4c, b.begin() + pay + 0x5c);
    }
    return {};
}
bool has(const std::vector<uint32_t>& v, uint32_t x) {
    for (uint32_t y : v)
        if (y == x) return true;
    return false;
}
EditDef edit(const std::string& json_text, const std::string& mod, size_t seq = 0) {
    EditDef e;
    std::string why;
    if (!parse_edit(json::parse(json_text), &e, &why)) std::printf("  (parse: %s)\n", why.c_str());
    e.owner_id = mod, e.seq = seq;
    return e;
}
Def node(const std::string& json_text, const std::string& mod) {
    Def d;
    std::string why;
    if (!parse_node(json::parse(json_text), &d.node, &why)) std::printf("  (parse: %s)\n", why.c_str());
    d.owner_id = mod;
    return d;
}
// kiln#286: a game tree of `base` nodes without links: id 1 a root, ids 2..base passive nodes
std::vector<uint8_t> bare_game(uint32_t base) {
    std::vector<uint8_t> game(16 + base * kNode);
    blob(game, 0, 16, base);
    blob(game, 8, game.size(), 0);
    for (uint32_t i = 0; i < base; ++i) {
        const size_t at = 16 + i * kNode;
        w32(game, at, i + 1);
        game[at + F::type] = i == 0 ? kRoot : kPassive;
    }
    return game;
}
// kiln#286: `n` nodes of one mod section: the first an entry, each the next one's "from", and each index in `bridges` also linked
// from that game node (a "bridge" from a neighbouring spec). Fixed size: Def addresses are kept.
std::vector<Def> section_of(size_t n, const std::map<size_t, uint32_t>& bridges, const std::string& mod) {
    std::vector<Def> s(n);
    for (size_t i = 0; i < n; ++i) {
        Def& d = s[i];
        d.owner_id = mod;
        d.node.guid[0] = static_cast<uint8_t>(i + 1);
        d.node.guid[1] = static_cast<uint8_t>(mod.size());
        d.node.guid[2] = static_cast<uint8_t>((i + 1) >> 8);  // 0 below 255 nodes: the ids of small sections stay as they were
        d.node.id = fnv1a(d.node.guid, 16);
        d.node.name = mod + "_" + std::to_string(i);
        d.node.entry = i == 0;
        d.node.has_pos = true;
        d.node.y = 200;
        d.node.x = 100.0f * static_cast<float>(i);
        if (i) d.node.from.push_back(s[i - 1].node.name);
        if (auto b = bridges.find(i); b != bridges.end()) {
            char ref[16];
            std::snprintf(ref, sizeof ref, "0x%08x", b->second);
            d.node.from.push_back(ref);
        }
    }
    return s;
}

// kiln#395: a join as the login guard runs it (skills.cpp): the repair before the check, then at every "no" of the check rescue_plan
// and the check again next step. `answer` is that check: what the game, or another mod, says about the list it is given. Every
// shadow node of `sg` is learned. The limit of rescues is only there so that one that never ends fails the test.
struct Join {
    bool passed = false;
    int rescues = 0;
    std::vector<uint32_t> left;  // the listed ids at the end
};
template <class Answer>
Join join_check(const repair::Graph& g, const repair::ShadowGraph* sg, std::vector<uint32_t> ids, Answer&& answer) {
    const std::vector<uint8_t> lv(ids.size(), 1 << 5);
    const int n = static_cast<int>(ids.size());
    auto has = [&](uint32_t) { return sg != nullptr; };
    auto combined = [&](bool unseen_learned) {
        return repair::plan_combined(g, sg, sg != nullptr, has, ids.data(), lv.data(), n, unseen_learned);
    };
    auto take = [&](const repair::Plan& p) {
        for (int s : p.strip) ids[s] = 0;
    };
    Join j;
    take(combined(true));
    for (;;) {
        j.left.clear();
        for (uint32_t id : ids)
            if (id) j.left.push_back(id);
        if (answer(j.left)) {
            j.passed = true;
            return j;
        }
        const repair::Plan p = repair::rescue_plan(g, combined(false), ids.data(), lv.data(), n);
        if (p.strip.empty() || j.rescues >= 100) return j;  // the "no" stands
        take(p);
        ++j.rescues;
    }
}
// the game's own walk: every listed node is linked to a root, `theirs` (another mod's own store) being learned too
bool walk_says_linked(const repair::Graph& g, std::vector<uint32_t> listed, const std::vector<uint32_t>& theirs = {}) {
    listed.insert(listed.end(), theirs.begin(), theirs.end());
    const std::vector<uint8_t> lv(listed.size(), 1 << 5);
    return repair::plan(g, listed.data(), lv.data(), static_cast<int>(listed.size()), false).strip.empty();
}
}  // namespace

int main() {
    const Res res = resource();
    const std::vector<uint8_t>& v = res.b;
    std::vector<Def*> none;

    std::puts("== parse");
    {
        EditDef e;
        std::string why;
        bool ok = parse_edit(json::parse(R"({"node": "0x20", "type": "Root"})"), &e, &why);
        check(!ok && why.find("root") != std::string::npos, "an edit into a root is refused: " + why);
        ok = parse_edit(json::parse(R"({"node": "0x20", "colour": 1})"), &e, &why);
        check(!ok && why.find("colour") != std::string::npos, "an unknown field is named: " + why);
        ok = parse_edit(json::parse(R"({"node": "ember"})"), &e, &why);
        check(!ok, "an edit names a game node by its 0x id: " + why);
        NodeDef d;
        ok = parse_node(json::parse(R"({"guid": "3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21", "name": "x"})"), &d, &why);
        check(!ok, "a node without links and not an entry is refused: " + why);
        check(parse_node(json::parse(R"({"guid": "3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21", "name": "x", "entry": true, "position": [9000, 100]})"), &d, &why) && d.entry,
              "an entry node needs no link");
    }

    std::puts("== learned and unlearned pictures");
    {
        auto game = v;
        const size_t a = node_off(game, A);
        w32(game, a + F::icon_act, 0x11);
        w32(game, a + F::icon_in, 0x22);
        const std::string active = "00000033-1234-4321-abcd-123456789abc";
        const std::string grey = "00000044-1234-4321-abcd-123456789abc";
        uint8_t seed[16], first[16], second[16];
        guid_parse(active, seed);
        icon_guid(seed, first);
        icon_guid(seed, second, true);
        check(guid_str(first) == "00000033-1234-4321-c2cd-123456789a96" && std::memcmp(first, second, 16),
              "the active PNG keeps its old key and the inactive PNG gets a different key");
        const json base = {{"guid", "3e2f6a1b-7c48-4d95-a1e3-5b9c0d7e8f21"}, {"name", "pictures"},
                           {"from", {"0x20"}}, {"like", "0x20"}};
        auto pictures = [](const Built& b, uint32_t id, uint32_t learned, uint32_t unlearned) {
            if (b.bytes.empty()) return false;
            const size_t at = node_off(b.bytes, id);
            return at && r32(b.bytes, at + F::icon_act) == learned && r32(b.bytes, at + F::icon_in) == unlearned;
        };
        auto added = [&](json fields, uint32_t learned, uint32_t unlearned) {
            json j = base;
            j.update(fields);
            Def d = node(j.dump(), "tester");
            std::vector<Def*> defs{&d};
            auto b = build(game.data(), game.size(), defs, false, true, false);
            return pictures(b, d.node.id, learned, unlearned);
        };
        check(added(json::object(), 0x11, 0x22), "both pictures come from like by default");
        check(added({{"icon", active}}, 0x33, 0x33), "one picture still sets both");
        check(added({{"icon", active}, {"iconInactive", grey}}, 0x33, 0x44), "added node uses two pictures");
        check(added({{"iconInactive", grey}}, 0x11, 0x44), "inactive alone keeps the like node's learned picture");
        check(added({{"icon", active}, {"iconInactiveFile", "missing.png"}}, 0x33, 0x22),
              "an unserved inactive PNG uses the like node's unlearned picture");
        auto edited = [&](std::vector<EditDef*> eds) {
            return build(game.data(), game.size(), none, false, true, false, nullptr, &eds);
        };
        EditDef inactive = edit(json{{"node","0x20"}, {"iconInactive",grey}}.dump(), "one");
        auto b = edited({&inactive});
        check(b.edited.count(A) && pictures(b, A, 0x11, 0x44), "inactive-only edit leaves the learned picture alone");
        EditDef learned = edit(json{{"node","0x20"}, {"icon",active}}.dump(), "two");
        check(pictures(edited({&learned}), A, 0x33, 0x33), "one picture still edits both");
        check(pictures(edited({&learned, &inactive}), A, 0x33, 0x44), "different mods can supply the two pictures");
        EditDef png = edit(json{{"node","0x20"}, {"iconFile","colour.png"}, {"iconInactiveFile","grey.png"}}.dump(), "one");
        check(png.icon.file == "colour.png" && png.icon_inactive.file == "grey.png", "the two PNG paths are independent");
        guid_parse(active, png.icon.guid);
        guid_parse(grey, png.icon_inactive.guid);
        png.icon.ready = true;
        check(pictures(edited({&png}), A, 0x33, 0x22), "unserved grey PNG keeps the original unlearned picture");
        png.icon_inactive.ready = true;
        check(pictures(edited({&png}), A, 0x33, 0x44), "a later build can serve both PNGs");
        png.icon.ready = false;
        check(pictures(edited({&png}), A, 0x11, 0x44), "unserved colour PNG keeps the original learned picture");
        EditDef both = edit(json{{"node","0x20"}, {"icon",active}, {"iconInactive",grey}}.dump(), "one");
        b = edited({&both});
        check(pictures(b, A, 0x33, 0x44), "edit uses two pictures");
        both.icon.check_cache(KILN_ICON_NONE);
        both.icon_inactive.check_cache(KILN_ICON_PENDING);
        check(pictures(edited({&both}), A, 0x33, 0x22), "a game's GUID passes but a pending registered GUID falls back");
        both.icon_inactive.check_cache(KILN_ICON_FAILED);
        check(pictures(edited({&both}), A, 0x33, 0x22), "a failed registered GUID falls back");
        both.icon_inactive.check_cache(KILN_ICON_SERVED);
        check(pictures(edited({&both}), A, 0x33, 0x44), "a served registered GUID can be used");
        both.icon_inactive.check_cache(KILN_ICON_NONE);
        check(pictures(edited({&both}), A, 0x33, 0x22), "a withdrawn registration does not become a game GUID");
        if (!b.bytes.empty()) {
            const auto row = base_tree_snapshot(b.bytes.data(), b.bytes.size())["nodes"][1];
            check(row.value("icon", "") == active && row.value("iconInactive", "") == grey, "snapshot reads both GUIDs");
        }
        NodeDef d;
        auto invalid = base;
        invalid["iconInactive"] = "bad";
        std::string why;
        check(!parse_node(invalid, &d, &why) && why.find("iconInactive") != std::string::npos, "invalid inactive GUID refused");
    }

    std::puts("== custom level-scaled descriptions");
    {
        const json sample = json::parse(R"({
          "guid":"b659ac6b-7ab5-448a-be69-df13151e07ff","name":"rune_edge","position":[7000,4300],
          "entry":true,"maxLevel":3,
          "texts":{"*":{"name":"Rune Edge","description":"<b>%k</b> damage, %k mana.","perLevel":"%k damage, %k mana per level"},
                   "de":{"description":"Schaden: %k, Mana: %k."}},
          "tooltipValues":[{"perLevel":0.04,"format":"percent"},{"perLevel":1,"format":"integer"}]
        })");
        for (const auto& bad : {R"([])", R"({})", R"([{"perLevel":1}])", R"([{"format":"integer","perLevel":1.5}])",
                                R"([{"format":"integer","perLevel":1.0000000001}])", R"([{"format":"percent","perLevel":1e307}])",
                                R"([{"format":"integer","perLevel":1e308}])", R"([{"format":"percent","perLevel":"4"}])",
                                R"([{"format":"double","perLevel":4}])", R"([{"format":"integer","perLevel":1,"extra":true}])",
                                R"([{"format":"percent","perLevel":0.04}])"}) {
            NodeDef d;
            auto j = sample;
            j["tooltipValues"] = json::parse(bad);
            std::string why;
            check(!parse_node(j, &d, &why) && why.find("tooltipValues") != std::string::npos,
                  std::string("refuse invalid tooltipValues or mismatched %k count: ") + bad);
        }
        Def custom = node(sample.dump(), "tester");
        std::vector<Def*> defs{&custom};
        Built result = build(v.data(), v.size(), defs, false, true, true);
        const size_t at = node_off(result.bytes, custom.node.id);
        check(at && custom.state == kInTree && custom.shadow && result.bytes[at + F::max_level] == 3,
              "a three-level shadow entry needs no donor");
        const uint8_t zero[16] = {};
        check(at && !std::memcmp(result.bytes.data() + at + F::impact, zero, sizeof zero) &&
                  !r32(result.bytes, at + F::cfg_simple + 4) && !r32(result.bytes, at + F::cfg_scaled + 4) &&
                  !r32(result.bytes, at + F::ui + 4), "no program, configs or resource UI rows attached");
        std::map<uint32_t, json> texts;
        const auto tags = tooltip::publish(custom, [&](uint32_t id, const json& per) { texts[id] = per; });
        check(tags[1] && tags[1] == custom.tag[1] && !tags[4] && texts.size() == 5 &&
              texts[custom.tag[0]]["*"] == "Rune Edge" && texts[custom.tag[2]]["*"] == "4% damage, 1 mana per level",
              "one translated description per level and a fixed per-level line");
        check(texts[tags[1]]["*"] == "<b>4%</b> damage, 1 mana." && texts[tags[2]]["*"] == "<b>8%</b> damage, 2 mana." &&
              texts[tags[3]]["*"] == "<b>12%</b> damage, 3 mana." && texts[tags[3]]["de"] == "Schaden: 12%, Mana: 3.",
              "percent and integer in placeholder order, preserving markup and translations");
        check(tooltip::expand("%k", {{0.15, true}}, 2) == "30%" && tooltip::expand("%k", {{-2, false}}, 3) == "-6" &&
              tooltip::expand("%k", {{0.004, true}}, 3) == "1%" && tooltip::expand("100%", {}, 3) == "100%",
              "Healer 2/3, negatives, rounding after scaling, and static text");
        using Tap = kiln::gate::functions::skills::treePageDescription::tap_descriptionTag;
        const tooltip::Layout layout{0, 72, 64, 65, 66, 67};
        uint8_t entry[80]{}, record[68]{};
        const uintptr_t rec = reinterpret_cast<uintptr_t>(record);
        std::memcpy(entry, &custom.node.id, 4);
        std::memcpy(entry + 72, &rec, sizeof rec);
        tooltip::Descriptions map{{custom.node.id, tags}};
        auto draw = [&](uint8_t value, uint8_t low, bool learned, uint32_t tag, bool fault = false) {
            record[64] = 3, record[65] = value, record[66] = low, record[67] = learned;
            KilnRegisters regs{};
            regs.r14 = reinterpret_cast<uintptr_t>(entry), regs.rcx = 11, regs.rdx = tag;
            auto ev = Tap::ModifyEvent::from_regs_(&regs, 0);
            auto read = [&](uintptr_t at, void* out, size_t len) {
                if (fault && at == rec + 64) return false;
                std::memcpy(out, reinterpret_cast<void*>(at), len);
                return true;
            };
            check(tooltip::select(ev, layout, map, read) != fault, "report a failed read only on fault");
            ev.flush_(&regs);
            check(regs.r14 == reinterpret_cast<uintptr_t>(entry) && regs.rcx == 11, "only the tag changes");
            return regs.rdx;
        };
        check(draw(0, 0, false, tags[1]) == tags[1] && draw(3, 0, false, tags[1]) == tags[1],
              "0/3 previews level one even with a stale level byte");
        check(draw(2, 0, true, tags[1]) == tags[2] && draw(2, 1, true, tags[1]) == tags[3] &&
              draw(1, 0, true, tags[1]) == tags[1], "shadow level, pending level and refund");
        check(draw(2, 0, true, 999) == 999 && draw(2, 0, true, tags[1], true) == tags[1] &&
              draw(3, 1, true, tags[1]) == tags[1] && draw(0, 0, true, tags[1]) == tags[1],
              "an unrelated tag, an unreadable, zero or over-max level pass through");
        // Null record pointer on a matching node reports fault and leaves ev.tag unchanged.
        {
            uint8_t null_entry[80]{};
            std::memcpy(null_entry, &custom.node.id, 4);
            KilnRegisters regs{};
            regs.r14 = reinterpret_cast<uintptr_t>(null_entry), regs.rdx = tags[1];
            auto ev = Tap::ModifyEvent::from_regs_(&regs, 0);
            auto read_mem = [](uintptr_t at, void* out, size_t len) {
                std::memcpy(out, reinterpret_cast<void*>(at), len);
                return true;
            };
            check(!tooltip::select(ev, layout, map, read_mem) && ev.tag == tags[1],
                  "null page record on a tracked node faults without changing the tag");
        }
        // Non-overlapping entry layout with id after record is accepted and still guards pointer wrap.
        {
            const tooltip::Layout swapped{16, 0, 64, 65, 66, 67};
            const tooltip::Layout overlap{4, 0, 64, 65, 66, 67};
            check(swapped.ok() && !overlap.ok(), "accept non-overlapping id after record and reject overlap");
            uint8_t swapped_entry[32]{};
            std::memcpy(swapped_entry + 16, &custom.node.id, 4);
            std::memcpy(swapped_entry, &rec, sizeof rec);
            record[64] = 3, record[65] = 2, record[66] = 0, record[67] = 1;
            KilnRegisters regs{};
            regs.r14 = reinterpret_cast<uintptr_t>(swapped_entry), regs.rdx = tags[1];
            auto ev = Tap::ModifyEvent::from_regs_(&regs, 0);
            auto read_mem = [](uintptr_t at, void* out, size_t len) {
                std::memcpy(out, reinterpret_cast<void*>(at), len);
                return true;
            };
            check(tooltip::select(ev, swapped, map, read_mem) && ev.tag == tags[2],
                  "swapped id/record layout reads level and selects the matching description tag");
            KilnRegisters wrap{};
            wrap.r14 = UINTPTR_MAX - 18, wrap.rdx = tags[1];
            auto wrap_ev = Tap::ModifyEvent::from_regs_(&wrap, 0);
            check(!tooltip::select(wrap_ev, swapped, map, [](uintptr_t, void*, size_t) { return true; }),
                  "reject wrapped entry pointer against id span when id follows record");
        }
        // Static description (placeholders only in perLevel) and single-level nodes publish level-one text without tap overrides.
        {
            auto static_desc = sample;
            static_desc["guid"] = "b659ac6b-7ab5-448a-be69-df13151e07fd";
            static_desc["name"] = "rune_static_desc";
            static_desc["texts"] = json{{"*", {{"name", "Static Desc"}, {"description", "Unlocks Spellblade."}, {"perLevel", "+%k and +%k per level"}}}};
            Def sd = node(static_desc.dump(), "tester");
            auto single_lvl = sample;
            single_lvl["guid"] = "b659ac6b-7ab5-448a-be69-df13151e07fc";
            single_lvl["name"] = "rune_one_level";
            single_lvl["maxLevel"] = 1;
            Def sl = node(single_lvl.dump(), "tester");
            std::vector<Def*> extra{&sd, &sl};
            (void)build(v.data(), v.size(), extra, false, true, true);
            std::map<uint32_t, json> sd_texts, sl_texts;
            const auto sd_tags = tooltip::publish(sd, [&](uint32_t id, const json& per) { sd_texts[id] = per; });
            const auto sl_tags = tooltip::publish(sl, [&](uint32_t id, const json& per) { sl_texts[id] = per; });
            check(!sd_tags[1] && sd_texts.size() == 3 && sd_texts[sd.tag[1]]["*"] == "Unlocks Spellblade." &&
                      sd_texts[sd.tag[2]]["*"] == "+4% and +1 per level",
                  "static description with perLevel %k publishes once without activating a tap entry");
            check(!sl_tags[1] && sl_texts.size() == 3 && sl_texts[sl.tag[1]]["*"] == "<b>4%</b> damage, 1 mana.",
                  "single-level node expands level one without activating a tap entry");
        }
        map.clear();
        check(draw(2, 0, true, tags[1]) == tags[1], "the next tree has no override");
        auto beside = sample;
        beside["guid"] = "b659ac6b-7ab5-448a-be69-df13151e07fe";
        beside["name"] = "rune_echo";
        Def second = node(beside.dump(), "tester");
        defs.push_back(&second);
        result = build(v.data(), v.size(), defs, false, true, true);
        const auto others = tooltip::publish(second, [&](uint32_t id, const json& per) { texts[id] = per; });
        check(others[1] && others[1] == second.tag[1] && texts.size() == 10,
              "consecutive node GUIDs keep every description and per-level line distinct");
        auto no_read = [](uintptr_t, void*, size_t) { return true; };
        KilnRegisters invalid{};
        invalid.r14 = UINTPTR_MAX - 2;
        invalid.rdx = tags[1];
        auto bad_entry = Tap::ModifyEvent::from_regs_(&invalid, 0);
        map.emplace(custom.node.id, tags);
        check(!tooltip::select(bad_entry, layout, map, no_read) && !tooltip::Layout{INT64_MAX, 72, 64, 65, 66, 67}.ok(),
              "reject wrapped pointers and offsets before the first read");
    }

    std::puts("== incoming link colour is presentation only");
    {
        EditDef tint = edit(R"({"node":"0x20","linkColor":"#ff9900"})", "alpha");
        EditDef missing = edit(R"({"node":"0xdeadbeef","linkColor":"#ff3300"})", "beta");
        std::vector<EditDef*> eds{&tint, &missing};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        check(tint.state == kInTree && b.bytes == v && b.edited.empty() && !b.repair,
              "an incoming tint changes no tree byte and requests no repair");
        check(missing.state == kError && missing.error.find("not a node") != std::string::npos,
              "a link colour on a missing game node is refused");
    }
    std::puts("== in-place edits");
    {
        EditDef pos = edit(R"({"node": "0x40", "position": [3047, 4256], "cost": 2, "class": "Mage", "displayName": "Spellblade Edge"})", "alpha");
        EditDef lvl = edit(R"({"node": "0x30", "maxLevel": 3})", "alpha", 1);           // B gets levels: a slot from the pool
        EditDef lower = edit(R"({"node": "0x20", "maxLevel": 1, "amount": 4})", "alpha", 2);  // A: 3 -> 1 levels, +4
        std::vector<EditDef*> eds = {&pos, &lvl, &lower};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        const size_t c = node_off(b.bytes, C), bb = node_off(b.bytes, B), a = node_off(b.bytes, A);
        float x = 0, y = 0;
        std::memcpy(&x, b.bytes.data() + c + F::pos, 4), std::memcpy(&y, b.bytes.data() + c + F::pos + 4, 4);
        uint16_t cost = 0;
        std::memcpy(&cost, b.bytes.data() + c + F::cost, 2);
        check(x == 3047 && y == 4256 && cost == 2 && b.bytes[c + F::cls] == 1, "C moved to (3047, 4256), costs 2, is a Mage node");
        uint8_t g[16];
        edit_guid(C, g);
        check(r32(b.bytes, c + F::name) == text_tag(g, 0) && pos.tag[0] == text_tag(g, 0) && b.edit_texts.size() == 1,
              "C's name is the edit's own text tag (handed to the game's loca)");
        check(b.bytes[bb + F::max_level] == 3 && b.bytes[bb + F::level_index] == 1 && b.free_levels == 98,
              "B has 3 levels in the first free level slot (1; 98 of 1..99 left)");
        uint32_t amount = 0;
        check(b.bytes[a + F::max_level] == 1 && ref_of(b.bytes, A, kConfigAmount, &amount).size() == 16 && amount == 4,
              "A has 1 level and gives +4 (its amount config)");
        check(b.repair && b.edited.count(A) && b.edited.count(B) && b.edited.count(C) && !b.edited.count(D),
              "maxLevel edits ask for the save repair; D is not edited");
        uint16_t vcost = 0;
        std::memcpy(&vcost, v.data() + 16 + 3 * kNode + F::cost, 2);
        check(vcost == 1 && r32(v, 16 + 3 * kNode + F::name) == 0 && std::equal(v.begin() + 16, v.end(), b.bytes.begin() + 16),
              "the game's own bytes are unchanged (the edits are in Kiln's copy)");
        const json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>(), "verify accepts the edits: " + vr.dump());
        const json strict = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size());
        check(!strict["ok"].get<bool>(), "and without the edited set it finds them");
        check(pos.state == kInTree && lvl.state == kInTree && lower.state == kInTree, "every edit is in the tree");
    }

    std::puts("== links: replace, add, remove");
    {
        EditDef relink = edit(R"({"node": "0x40", "links": ["0x10"]})", "alpha");   // C hangs on R now, not on B
        EditDef add = edit(R"({"node": "0x50", "addLinks": ["0x70"]})", "alpha", 1);  // D <- E (between the two roots' trees)
        EditDef rm = edit(R"({"node": "0x30", "removeLinks": ["0x99", "0x50"]})", "alpha", 2);  // unknown; not linked
        std::vector<EditDef*> eds = {&relink, &add, &rm};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        const std::vector<uint32_t> ls = link_ids(b.bytes);
        check(!has(ls, L_BC) && b.removed_links == 1 && ls.size() == 6, "B -> C is gone from the links (the screen draws no more of it): " + std::to_string(ls.size()));
        check(list_of(b.bytes, B, F::out).empty() && list_of(b.bytes, C, F::in).size() == 1, "B's and C's lists lost it; C has one incoming link");
        check(list_of(b.bytes, R, F::out).size() == 3 && list_of(b.bytes, R, F::out)[0] == L_RA && list_of(b.bytes, R, F::out)[1] == L_RD,
              "R's list keeps its game links first, then R -> C");
        check(list_of(b.bytes, D, F::in).size() == 2 && list_of(b.bytes, E, F::out).size() == 1, "E -> D is in E's outgoing and D's incoming lists");
        check(rm.notes.size() == 2, "removeLinks names what it could not do (" + std::to_string(rm.notes.size()) + " notes)");
        const json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>() && vr["removedLinks"] == 1, "verify: " + vr.dump());
        check(b.repair, "a link taken away asks for the save repair");
    }

    std::puts("== hidden nodes");
    {
        EditDef hide = edit(R"({"node": "0x30", "hidden": true})", "alpha");
        Def kid = node(R"({"guid": "4f307b2c-8d59-4ea6-b2f4-6cad1e8f9032", "name": "kid", "from": ["0x30", "0x40"], "maxLevel": 2})", "beta");
        std::vector<Def*> defs = {&kid};
        std::vector<EditDef*> eds = {&hide};
        Built b = build(v.data(), v.size(), defs, false, true, false, nullptr, &eds);
        int ci = -1, ki = -1;
        node_off(b.bytes, C, &ci), node_off(b.bytes, kid.node.id, &ki);
        check(!node_off(b.bytes, B) && b.hidden_nodes == 1 && r32(b.bytes, 4) == 7, "B is not in the tree (6 game nodes + kid)");
        check(ci == 2 && ki == 6 && kid.index == 6, "the nodes after it close up: C at 2, kid at 6");
        check(!has(link_ids(b.bytes), L_AB) && !has(link_ids(b.bytes), L_BC) && b.removed_links == 2, "its two links are gone");
        check(list_of(b.bytes, kid.node.id, F::in).size() == 1 && list_of(b.bytes, C, F::out).size() == 1, "kid keeps its link with C, not B");
        check(kid.state == kInTree && !kid.shadow && kid.level_index == 1, "kid is native (C anchors it) with a level slot");
        LinkDef ld;
        ld.from = "0x10", ld.to = "0x30", ld.owner_id = "gamma";
        std::vector<LinkDef*> lds = {&ld};
        build(v.data(), v.size(), defs, false, true, false, &lds, &eds);
        check(ld.state == kError && ld.error.find("hidden") != std::string::npos, "a registry link with a hidden node is refused: " + ld.error);
        const json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>() && vr["hidden"] == 1, "verify: " + vr.dump());
        EditDef show = edit(R"({"node": "0x30", "hidden": false})", "zeta");  // a later mod (by id) shows it again
        std::vector<EditDef*> both = {&show, &hide};
        Built b2 = build(v.data(), v.size(), none, false, true, false, nullptr, &both);
        check(node_off(b2.bytes, B) != 0 && hide.notes.size() == 1, "a later mod's \"hidden\": false wins, and the earlier edit says so");
        // a node with levels hidden frees its slot for an edit that needs one, after the game's unused ones
        EditDef hide_a = edit(R"({"node": "0x20", "hidden": true})", "alpha");
        std::vector<EditDef*> e2 = {&hide_a};
        Built b3 = build(v.data(), v.size(), none, false, true, false, nullptr, &e2);
        check(b3.free_levels == 100, "hiding A (levelIndex 0) gives its level slot back: all 100 free");
    }

    std::puts("== conflicts and refusals");
    {
        EditDef first = edit(R"({"node": "0x40", "cost": 5})", "beta");
        EditDef later = edit(R"({"node": "0x40", "cost": 7})", "alpha");  // alpha applies first, beta wins
        EditDef kiln = edit(R"({"node": "0xdeadbeef", "cost": 1})", "alpha");
        std::vector<EditDef*> eds = {&first, &later, &kiln};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        uint16_t cost = 0;
        std::memcpy(&cost, b.bytes.data() + node_off(b.bytes, C) + F::cost, 2);
        check(cost == 5 && later.notes.size() == 1 && first.notes.empty(), "mods apply in id order: beta's cost 5 wins over alpha's 7");
        check(kiln.state == kError && kiln.error.find("not a node") != std::string::npos, "an edit of an unknown node is refused: " + kiln.error);
    }

    std::puts("== effects: refs, attribute, like");
    {
        EditDef str = edit(std::string(R"({"node": "0x20", "attribute": ")") + kStrength + R"(", "amount": 2})", "alpha");
        EditDef d_attr = edit(std::string(R"({"node": "0x50", "attribute": ")") + kStrength + R"(", "amount": 3})", "alpha", 1);
        std::vector<EditDef*> eds = {&str, &d_attr};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        uint8_t g[16];
        guid_parse(kStrength, g);
        uint32_t amount = 0;
        const std::vector<uint8_t> ra = ref_of(b.bytes, A, kConfigAttribute), rd = ref_of(b.bytes, D, kConfigAttribute, nullptr);
        check(ra.size() == 16 && std::memcmp(ra.data(), g, 16) == 0, "A raises Strength now (its AttributeReference)");
        ref_of(b.bytes, D, kConfigAmount, &amount);
        check(rd.size() == 16 && std::memcmp(rd.data(), g, 16) == 0 && amount == 3 &&
                  std::memcmp(b.bytes.data() + node_off(b.bytes, D) + F::impact, kAttributeProgram, 16) == 0,
              "D (a passive without the configs) gets the attribute program, Strength +3");
        check(ref_of(v, A, kConfigAttribute) == std::vector<uint8_t>(kInt, kInt + 16), "the game's own A still says Intelligence");
        Def n = node(std::string(R"({"guid": "5a418c3d-9e6a-4fb7-83d7-7dbe2f9a0143", "name": "str", "from": ["0x50"], "attribute": ")") + kStrength + R"(", "amount": 5})", "beta");
        std::vector<Def*> defs = {&n};
        Built b2 = build(v.data(), v.size(), defs, false, true, false);
        amount = 0;
        const std::vector<uint8_t> rn = ref_of(b2.bytes, n.node.id, kConfigAttribute);
        ref_of(b2.bytes, n.node.id, kConfigAmount, &amount);
        check(rn.size() == 16 && std::memcmp(rn.data(), g, 16) == 0 && amount == 5 && b2.bytes[node_off(b2.bytes, n.node.id) + F::type] == kAttribute,
              "an added node with only \"attribute\" is an attribute node: Strength +5");
        EditDef named = edit(R"({"node": "0x20", "attribute": "strength"})", "alpha");
        check(named.refs.size() == 1 && std::memcmp(named.refs[0].second.data(), g, 16) == 0, "\"attribute\" takes the six primaries by name");
        EditDef like = edit(R"({"node": "0x50", "like": "0x20"})", "alpha");
        std::vector<EditDef*> e2 = {&like};
        Built b3 = build(v.data(), v.size(), none, false, true, false, nullptr, &e2);
        check(ref_of(b3.bytes, D, kConfigAttribute) == std::vector<uint8_t>(kInt, kInt + 16), "D like A: A's effect (Intelligence)");
    }

    std::puts("== mod sections: entry nodes");
    {
        Def entry = node(R"({"guid": "0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01", "name": "sb_start", "entry": true, "position": [9000, 4000], "cost": 1})", "spellblade");
        Def next = node(R"({"guid": "1c0e7a6f-3e50-4b54-ab54-7e4030f92b12", "name": "sb_edge", "from": ["sb_start"], "cost": 2, "maxLevel": 3})", "spellblade");
        std::vector<Def*> defs = {&entry, &next};
        Built b = build(v.data(), v.size(), defs, false, true, true);
        check(entry.shadow && next.shadow && entry.index >= 7 && b.shadow_nodes == 2, "the section is two shadow nodes (all native slots free: still shadow)");
        const ShadowNode* se = nullptr;
        for (const ShadowNode& s : b.shadow)
            if (s.id == entry.node.id) se = &s;
        auto has_root = [&](const Built& tree, uint32_t root) {
            const auto incoming = list_of(tree.bytes, entry.node.id, F::in);
            const size_t links = 8 + r32(tree.bytes, 8);
            for (uint32_t i = 0; i < r32(tree.bytes, 12); ++i) {
                const size_t at = links + i * kLink;
                if (r32(tree.bytes, at + 4) == root && r32(tree.bytes, at + 8) == entry.node.id &&
                    std::count(incoming.begin(), incoming.end(), r32(tree.bytes, at)) == 1) return true;
            }
            return false;
        };
        check(se && se->from.size() == 1 && se->from[0].first == R2 && se->from[0].second, "entry has one real root neighbour in the shadow table");
        check(has_root(b, R2) && b.added_links == 2, "the page sees the nearest root as an incoming neighbour before any node is learned");
        check(list_of(b.bytes, R2, F::out) == list_of(v, R2, F::out), "native walkers never follow a root into the shadow section");
        check(b.bytes[node_off(b.bytes, entry.node.id) + F::type] != kRoot, "it is never a Root in the resource (the game's root walk has no index bound)");
        float x = 0;
        std::memcpy(&x, b.bytes.data() + node_off(b.bytes, next.node.id) + F::pos, 4);
        check(x == 9140, "sb_edge sits 140 across from its entry node");
        Built off = build(v.data(), v.size(), defs, false, true, false);
        check(entry.state == kError && next.state == kError && entry.error.find("shadow") != std::string::npos,
              "without the shadow table the section is refused: " + entry.error);
        const json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>(), "verify: " + vr.dump());
        EditDef move = edit(R"({"node":"0x10","position":[9000,3990]})", "layout");
        std::vector<EditDef*> edits = {&move};
        Built moved = build(v.data(), v.size(), defs, false, true, true, nullptr, &edits);
        check(has_root(moved, R), "the nearest root follows gameTree.edits");
        entry.node.from = {"0x10"};
        Built anchored = build(v.data(), v.size(), defs, false, true, true);
        check(has_root(anchored, R) && anchored.added_links == 2, "an explicit incoming root stays the only root link");
        entry.node.from = {"0x20"};
        Built mixed = build(v.data(), v.size(), defs, false, true, true);
        check(has_root(mixed, R2) && mixed.added_links == 3 && list_of(mixed.bytes, entry.node.id, F::in).size() == 2,
              "an ordinary game neighbour does not make an entry depend on learning it");
        check(list_of(mixed.bytes, A, F::out) == list_of(v, A, F::out), "an entry's ordinary neighbour cannot traverse into shadow either");
        EditDef hide = edit(R"({"node":"0x60","hidden":true})", "layout");
        edits = {&hide};
        Built hidden = build(v.data(), v.size(), defs, false, true, true, nullptr, &edits);
        check(has_root(hidden, R) && !has_root(hidden, R2), "a hidden root is never a page anchor");
        EditDef hideOther = edit(R"({"node":"0x10","hidden":true})", "layout", 1);
        edits.push_back(&hideOther);
        Built rootless = build(v.data(), v.size(), defs, false, true, true, nullptr, &edits);
        check(!has_root(rootless, R) && !has_root(rootless, R2) &&
              std::any_of(rootless.problems.begin(), rootless.problems.end(), [](const auto& p) {
                  return p.find("sb_start") != std::string::npos && p.find("Out of Reach") != std::string::npos;
              }), "no roots left: warn by name instead of linking to a missing root");
        check(std::any_of(rootless.shadow.begin(), rootless.shadow.end(), [&](const auto& n) {
            return n.id == entry.node.id && std::any_of(n.from.begin(), n.from.end(), [](const auto& e) { return e.second; });
        }), "no roots left: the entry is still reachable through the shadow table");
        (void)off;
    }

    std::puts("== kiln#286: a native node never hangs on a shadow node of a section (bridges to game nodes)");
    {
        // cykel-far's repro: entry E (shadow), S from E, N from S, and N linked from a game node (a bridge) so it could get a native slot.
        // The game's Reachable and join check follow native lists only, so a native N next to the learned shadow S is never learnable
        // (and a character that learned it would lose it at the next join). A section is entirely shadow, bridges or not.
        Def se = node(R"({"guid": "5a1c0e11-6b2d-4c3e-8f40-0a1b2c3d4e51", "name": "cf_start", "entry": true, "position": [9000, 4000], "cost": 1})", "cykel");
        Def ss = node(R"({"guid": "5a1c0e11-6b2d-4c3e-8f40-0a1b2c3d4e52", "name": "cf_mid", "from": ["cf_start"], "cost": 1})", "cykel");
        Def sn = node(R"({"guid": "5a1c0e11-6b2d-4c3e-8f40-0a1b2c3d4e53", "name": "cf_far", "from": ["cf_mid", "0x40"], "cost": 1})", "cykel");
        std::vector<Def*> defs = {&se, &ss, &sn};
        const Built b = build(v.data(), v.size(), defs, false, true, true);
        check(se.shadow && ss.shadow && sn.shadow && b.shadow_nodes == 3,
              "entry, the node after it and the node bridged to a game node are all shadow nodes");
        check(sn.state == kInTree && sn.index >= 7, "the bridged node is in the tree, past the game's nodes (shadow, no mask bit)");
        const ShadowNode* nfar = nullptr;
        for (const ShadowNode& x : b.shadow)
            if (x.id == sn.node.id) nfar = &x;
        check(nfar && std::any_of(nfar->from.begin(), nfar->from.end(), [&](const auto& e) { return e.first == C && !e.second; }) &&
                  std::any_of(nfar->from.begin(), nfar->from.end(), [&](const auto& e) { return e.first == ss.node.id; }),
              "the bridge is a link of the shadow node: learning C (through its mask) opens it, as learning cf_mid does");
        check(list_of(b.bytes, C, F::out) == list_of(v, C, F::out) && list_of(b.bytes, C, F::in) == list_of(v, C, F::in),
              "the game's native walkers still never see the section through C");
        check(b.graph.size() == 7 && b.free_native_slots() == 256 - 7, "no native slot is used: the join check's graph is the game's tree");
        std::reverse(defs.begin(), defs.end());
        check(build(v.data(), v.size(), defs, false, true, true).bytes == b.bytes, "load order does not change the built resource");
        const json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>(), "verify: " + vr.dump());

        // the shadow table is off: nothing can be a shadow node, the entry is refused and what hangs on a game node stays native as before
        std::reverse(defs.begin(), defs.end());
        const Built off = build(v.data(), v.size(), defs, false, true, false);
        (void)off;
        check(se.state == kError && ss.state == kInTree && !ss.shadow && sn.state == kInTree && !sn.shadow,
              "without the shadow table the bridged part stays native as before and only the entry is refused: " + se.error);

        // a mod without an entry: the same chain and bridge keeps the native slots (an unchanged tree)
        Def pa = node(R"({"guid": "6b2d1f22-7c3e-4d4f-9a51-1b2c3d4e5f61", "name": "pl_a", "from": ["0x40"], "cost": 1})", "plain");
        Def pb = node(R"({"guid": "6b2d1f22-7c3e-4d4f-9a51-1b2c3d4e5f62", "name": "pl_b", "from": ["pl_a"], "cost": 1})", "plain");
        std::vector<Def*> plain = {&pa, &pb};
        const Built p = build(v.data(), v.size(), plain, false, true, true);
        check(!pa.shadow && !pb.shadow && pa.index == 7 && pb.index == 8 && p.shadow_nodes == 0 && p.graph.size() == 9,
              "a chain with no entry node keeps its native slots (trees without a section are unchanged)");

        // and next to the section (both in one world) the plain mod still has them: the section takes none
        Def pc = node(R"({"guid": "6b2d1f22-7c3e-4d4f-9a51-1b2c3d4e5f63", "name": "pl_c", "from": ["0x30"], "cost": 1})", "plain");
        std::vector<Def*> both = {&se, &ss, &sn, &pa, &pb, &pc};
        const Built mix = build(v.data(), v.size(), both, false, true, true);
        check(se.shadow && ss.shadow && sn.shadow && !pa.shadow && !pb.shadow && !pc.shadow && mix.shadow_nodes == 3 && mix.graph.size() == 10,
              "a section and a plain mod in one world: the section is shadow, the plain mod native");
    }

    std::puts("== kiln#286: a character from an older build (section nodes learned in native slots)");
    {
        // Before 0.2.0-dev.33.4 a section node linked to a game node took a native slot: here ol_mid (from the entry and A) and ol_far
        // (from ol_mid and C), laid out as a build without the shadow table still lays them out. A character took A, ol_mid, ol_far
        // and then C through ol_far (the game's Reachable follows a native node's links both ways), never B.
        Def oe = node(R"({"guid": "8d4f3b44-9e5a-4f6b-9c73-3d4e5f6a7b81", "name": "ol_start", "entry": true, "position": [9000, 4000], "cost": 1})", "older");
        Def om = node(R"({"guid": "8d4f3b44-9e5a-4f6b-9c73-3d4e5f6a7b82", "name": "ol_mid", "from": ["ol_start", "0x20"], "cost": 1})", "older");
        Def of = node(R"({"guid": "8d4f3b44-9e5a-4f6b-9c73-3d4e5f6a7b83", "name": "ol_far", "from": ["ol_mid", "0x40"], "cost": 1})", "older");
        std::vector<Def*> defs = {&oe, &om, &of};
        const Built old = build(v.data(), v.size(), defs, false, true, false);
        check(!om.shadow && !of.shadow && om.state == kInTree && of.state == kInTree && old.graph.size() == 9,
              "the older layout: both bridged nodes in native slots");
        uint32_t ids[5] = {A, om.node.id, of.node.id, C, 0};
        uint8_t lv[5] = {1 << 5, 1 << 5, 1 << 5, 1 << 5, 0};
        check(repair::plan(repair::make_graph(old.graph), ids, lv, 5).empty(), "the character's tree passed the join check there");
        // this build: the login guard moves every id that is a shadow node of the tree into the table (level kept; shadow::migrate)...
        const Built now = build(v.data(), v.size(), defs, false, true, true);
        std::set<uint32_t> table;
        for (const ShadowNode& x : now.shadow) table.insert(x.id);
        check(table.count(oe.node.id) && table.count(om.node.id) && table.count(of.node.id) && now.graph.size() == 7,
              "now the whole section is shadow nodes: ol_mid and ol_far move from the save into the table at the join");
        // ...and the login repair judges what is left before the game's check: C was reached only through ol_far, so it is taken out
        // (its point is free again) and A stays. The game's check passes: no reset of the whole tree.
        uint32_t rest[5] = {A, 0, 0, C, 0};
        const repair::Plan p = repair::plan(repair::make_graph(now.graph), rest, lv, 5);
        check(p.strip.size() == 1 && p.strip[0] == 3 && p.levels.empty(),
              "a game node learned only through a section node is taken out at the join (points back); the rest stays");
        uint32_t with_b[5] = {A, 0, 0, C, B};
        uint8_t lv_b[5] = {1 << 5, 0, 0, 1 << 5, 1 << 5};
        check(repair::plan(repair::make_graph(now.graph), with_b, lv_b, 5).empty(), "with B learned, C keeps its own path: nothing goes");
    }

    std::puts("== kiln#286: a full shadow table refuses with its own reason");
    {
        const std::vector<uint8_t> game = bare_game(243);
        std::vector<Def> huge = section_of(kMaxNodes - 243 + 2, {}, "huge");
        std::vector<Def*> defs;
        for (Def& d : huge) defs.push_back(&d);
        const Built b = build(game.data(), game.size(), defs, false, true, true);
        size_t refused = 0;
        bool reason = true;
        for (const Def& d : huge)
            if (d.state == kError) ++refused, reason &= d.error.find("4096 nodes in all") != std::string::npos && d.error.find("is off") == std::string::npos;
        check(b.nodes == kMaxNodes && b.shadow_nodes == kMaxNodes - 243 && refused == 2,
              "243 game nodes + 3855 section nodes: 3853 shadow nodes fill the 4096, 2 are refused");
        check(reason, "the refusal says the tree is full, not that the shadow table is off");
    }

    std::puts("== kiln#286: cykel-far's tree (243 game nodes + a 22-node section with 3 bridges)");
    {
        const std::vector<uint8_t> game = bare_game(243);
        std::vector<Def> section = section_of(22, {{3, 0x00000002}, {9, 0x00000003}, {15, 0x00000004}}, "cykelfar");
        std::vector<Def*> defs;
        for (Def& d : section) defs.push_back(&d);
        const Built b = build(game.data(), game.size(), defs, false, true, true);
        const bool all_shadow = std::all_of(section.begin(), section.end(), [](const Def& d) { return d.shadow && d.state == kInTree; });
        check(b.nodes == 265 && b.shadow_nodes == 22 && all_shadow,
              "265 nodes (243 + 22), every node of the section a shadow node (it was 9 of them, 13 native next to the bridges)");
        check(b.free_native_slots() == 13 && b.graph.size() == 243, "the 13 native slots stay free for other mods; the join check's graph is the game's 243");
        size_t bridges = 0;
        for (const ShadowNode& x : b.shadow)
            for (const auto& [src, root] : x.from) bridges += src >= 2 && src <= 4 && !root;
        check(bridges == 3, "the 3 bridges are links of their shadow nodes, one from each game node");
        // the bridged section works from the game side too: nothing of the game's native lists changed
        check(list_of(b.bytes, 2, F::out).empty() && list_of(b.bytes, 3, F::out).empty() && list_of(b.bytes, 4, F::out).empty(),
              "the bridge game nodes' own link lists stay the game's (no index past 255 can reach the game's walkers)");
        // other mods get the native slots the section no longer takes
        Def other = node(R"({"guid": "7c3e2a33-8d4f-4e5a-8b62-2c3d4e5f6a71", "name": "o_1", "from": ["0x00000005"], "cost": 1})", "other");
        defs.push_back(&other);
        const Built mix = build(game.data(), game.size(), defs, false, true, true);
        check(!other.shadow && other.state == kInTree && other.index == 243 && mix.shadow_nodes == 22 && mix.free_native_slots() == 12,
              "another mod's node takes a native slot next to the section");
        std::reverse(defs.begin(), defs.end());
        check(build(game.data(), game.size(), defs, false, true, true).bytes == mix.bytes, "load order does not change the built resource");
        // the same 22 nodes with no entry: the chain keeps 13 native slots and the rest are shadow nodes (unchanged)
        std::vector<Def> chain = section_of(22, {{0, 0x00000002}, {9, 0x00000003}, {15, 0x00000004}}, "chain");
        chain[0].node.entry = false;
        std::vector<Def*> cdefs;
        for (Def& d : chain) cdefs.push_back(&d);
        const Built c = build(game.data(), game.size(), cdefs, false, true, true);
        check(c.nodes == 265 && c.shadow_nodes == 9 && c.free_native_slots() == 0 && c.graph.size() == 256,
              "the same chain with no entry node: 13 native slots, 9 shadow nodes (unchanged)");
    }

    std::puts("== kiln#274: all 243 game nodes moved, with and without a link to an ordinary game node");
    {
        constexpr uint32_t base = 243;
        std::vector<uint8_t> game(16 + base * kNode);
        blob(game, 0, 16, base);
        blob(game, 8, game.size(), 0);
        std::vector<EditDef> moves(base);
        std::vector<EditDef*> edits;
        for (uint32_t i = 0; i < base; ++i) {
            const size_t at = 16 + i * kNode;
            w32(game, at, i + 1);
            game[at + F::type] = i == 0 ? kRoot : kPassive;
            auto& m = moves[i];
            m.node = i + 1;
            m.owner_id = "layout";
            m.has_pos = true;
            m.x = 100.0f * i;
            m.y = 50;
            edits.push_back(&m);
        }
        std::vector<Def> section(21);
        std::vector<Def*> defs;
        for (size_t i = 0; i < section.size(); ++i) {
            auto& d = section[i];
            d.owner_id = "section";
            d.node.guid[0] = static_cast<uint8_t>(i + 1);
            d.node.id = fnv1a(d.node.guid, 16);
            d.node.name = "section_" + std::to_string(i);
            d.node.entry = i == 0;
            d.node.has_pos = true;
            d.node.y = 200;
            d.node.x = 100.0f * i;
            if (i) d.node.from.push_back(section[i - 1].node.name);
            if (i == 1) d.node.from.push_back("0x00000002");
            defs.push_back(&d);
        }
        const Built full = build(game.data(), game.size(), defs, false, true, true, nullptr, &edits);
        check(full.nodes == 264 && full.edited_nodes == base && full.shadow_nodes == 21,
              "the world keeps all 264 nodes; the section, linked to a game node (kiln#286), is 21 shadow nodes");
        check(full.free_native_slots() == 13 && canvas::page_warning({}, full.nodes).find("At least 8 ") != std::string::npos,
              "264 nodes: warn about eight missing page entries when page_overflow is off");
        check(canvas::page_warning({}, full.nodes, canvas::PageReach::Expanded).empty(),
              "264 nodes fit without warning when skills.page_overflow is on");
        check(full.graph.size() == base && section.front().shadow && list_of(full.bytes, 1, F::out).empty(),
              "a real root link leaves native allocation and the native root walk alone");
        check(list_of(full.bytes, section.front().node.id, F::in).size() == 1, "the entry has an incoming link on the page");
        std::reverse(defs.begin(), defs.end());
        check(build(game.data(), game.size(), defs, false, true, true, nullptr, &edits).bytes == full.bytes,
              "load order does not change the built resource");
        std::reverse(defs.begin(), defs.end());
        defs.resize(13);
        const Built fits = build(game.data(), game.size(), defs, false, true, true, nullptr, &edits);
        check(fits.nodes == 256 && fits.edited_nodes == base && fits.shadow_nodes == 13 && fits.free_native_slots() == 13,
              "13 extra nodes fit on the page, all shadow nodes (the bridge to a game node keeps none native)");
        // The follow-up's smaller tree used no native slots. Keep only the links within the section.
        section[1].node.from.pop_back();
        const Built detached = build(game.data(), game.size(), defs, false, true, true, nullptr, &edits);
        check(detached.nodes == 256 && detached.shadow_nodes == 13 && detached.graph.size() == base &&
              detached.free_native_slots() == 13 && canvas::page_warning({}, detached.nodes).empty(),
              "13 shadow nodes fill the page with 13 native slots still free");
        defs.push_back(&section[13]);
        const Built overflow = build(game.data(), game.size(), defs, false, true, true, nullptr, &edits);
        check(overflow.nodes == 257 && overflow.shadow_nodes == 14 && overflow.graph.size() == base &&
              overflow.free_native_slots() == 13 && !canvas::page_warning({}, overflow.nodes).empty() &&
              canvas::page_warning({}, overflow.nodes, canvas::PageReach::Expanded).empty(),
              "one more shadow node warns when page_overflow is off and fits when page_overflow is on");
    }

    std::puts("== save repair (the game's join-check rules)");
    {
        EditDef hide = edit(R"({"node": "0x30", "hidden": true})", "alpha");  // C loses its only path (via B)
        EditDef lower = edit(R"({"node": "0x20", "maxLevel": 1})", "alpha", 1);
        std::vector<EditDef*> eds = {&hide, &lower};
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        const repair::Graph g = repair::make_graph(b.graph);
        check(g.roots.size() == 2 && g.nodes.size() == 6, "the graph: 6 native nodes, 2 roots");
        // the list: A level 3, C, D, E's id twice-free slots, an unknown id 0x99 (the strip's), B (hidden: unknown, the strip's)
        uint32_t ids[8] = {A, C, 0, D, 0x99, B, E, 0};
        uint8_t lv[8] = {3 << 5 | 1, 1 << 5, 0, 1 << 5, 1 << 5, 1 << 5, 1 << 5, 0};
        const repair::Plan p = repair::plan(g, ids, lv, 8);
        check(p.levels.size() == 1 && p.levels[0].first == 0 && p.levels[0].second == (1 << 5 | 1), "A's level 3 is cut to 1 (its low bits kept)");
        check(p.strip.size() == 1 && p.strip[0] == 1, "C (cut off from every root) is taken out; D and E stay");
        // a node with levels at level 0 is not unlocked: what hangs on it alone is cut off
        uint32_t ids2[3] = {A, D, 0};
        uint8_t lv2[3] = {0, 1 << 5, 0};
        const repair::Plan p2 = repair::plan(g, ids2, lv2, 3);
        check(p2.empty(), "A at level 0 is not unlocked and not a problem; D is reached from R");
        // reached through a node that is reached only backwards (the walk ignores link direction)
        EditDef flip = edit(R"({"node": "0x40", "links": [], "addLinks": ["0x50"]})", "alpha");
        std::vector<EditDef*> e2 = {&flip};
        Built b2 = build(v.data(), v.size(), none, false, true, false, nullptr, &e2);
        const repair::Graph g2 = repair::make_graph(b2.graph);
        uint32_t ids3[2] = {D, C};
        uint8_t lv3[2] = {1 << 5, 1 << 5};
        check(repair::plan(g2, ids3, lv3, 2).empty(), "C hangs on D (D -> C): reached");
        uint32_t ids4[1] = {C};
        uint8_t lv4[1] = {1 << 5};
        check(repair::plan(g2, ids4, lv4, 1).strip.size() == 1, "C without D: taken out");
        // a root in a list is reached only through an unlocked neighbour, as in the game
        uint32_t ids5[1] = {R2};
        uint8_t lv5[1] = {1 << 5};
        check(repair::plan(g2, ids5, lv5, 1).strip.size() == 1, "a lone root in the list would fail the game's walk: taken out");
        // no structural edit: nothing to repair for, but the graph is there (the login guard repairs against every tree)
        EditDef cosmetic = edit(R"({"node": "0x40", "position": [1, 2], "cost": 3})", "alpha");
        std::vector<EditDef*> e3 = {&cosmetic};
        const Built cb = build(v.data(), v.size(), none, false, true, false, nullptr, &e3);
        check(!cb.repair && cb.graph.size() == 7, "a position or cost edit makes no save invalid; the graph has all 7 nodes");
    }

    std::puts("== a save made under edits, back on the game's own tree (the mod removed)");
    {
        // with the mod: A has 5 levels, C hangs on R (its link with B cut); the character took A to 5 and C (not B)
        EditDef more = edit(R"({"node": "0x20", "maxLevel": 5})", "alpha");
        EditDef relink = edit(R"({"node": "0x40", "links": ["0x10"]})", "alpha", 1);
        std::vector<EditDef*> eds = {&more, &relink};
        const Built with = build(v.data(), v.size(), none, false, true, false, nullptr, &eds);
        const repair::Graph gw = repair::make_graph(with.graph);
        uint32_t ids[3] = {A, C, D};
        uint8_t lv[3] = {5 << 5, 1 << 5, 1 << 5};
        check(repair::plan(gw, ids, lv, 3).empty(), "under the mod's edits the save is valid (A at 5 of 5, C next to R)");
        // the mod is gone: the game's own tree, which the login guard repairs against too
        const Built game = build(v.data(), v.size(), none, false, true, false, nullptr, nullptr);
        check(game.bytes == v && game.graph.size() == 7, "no definitions: the game's bytes, and its graph");
        const repair::Plan p = repair::plan(repair::make_graph(game.graph), ids, lv, 3);
        check(p.levels.size() == 1 && p.levels[0].first == 0 && (p.levels[0].second >> 5) == 3, "A's level 5 is cut to the game's 3");
        check(p.strip.size() == 1 && p.strip[0] == 1, "C (no longer next to R, and B is not taken) is taken out; A and D stay");
        const std::vector<RepairNode> direct = native_graph(v.data(), v.size());
        check(direct.size() == 7 && repair::make_graph(direct).roots.size() == 2, "native_graph reads the game's resource itself");
    }

    std::puts("== one mod's link operations do not depend on the order it made them in");
    {
        // alpha: D's links cut ("links": []), and C linked with D. A client runs the code in this order, a dedicated server reads the
        // cache back by node: both must build the same links, and alpha's own new link is not cut by its own other edit
        EditDef cut = edit(R"({"node": "0x50", "links": []})", "alpha", 1);
        EditDef add = edit(R"({"node": "0x40", "addLinks": ["0x50"]})", "alpha", 2);
        std::vector<EditDef*> order1 = {&cut, &add};
        const Built b1 = build(v.data(), v.size(), none, false, true, false, nullptr, &order1);
        cut.seq = 2, add.seq = 1;
        std::vector<EditDef*> order2 = {&add, &cut};
        const Built b2 = build(v.data(), v.size(), none, false, true, false, nullptr, &order2);
        check(b1.bytes == b2.bytes, "the same bytes whichever order the two edits came in");
        check(!has(link_ids(b1.bytes), L_RD) && list_of(b1.bytes, D, F::out).size() == 1, "R -> D is cut, D -> C is in (D's outgoing list)");
        check(layout_digest(b1.bytes.data(), b1.bytes.size()) == layout_digest(b2.bytes.data(), b2.bytes.size()), "and the same layout digest");
        // a later mod (by id) still cuts an earlier mod's link
        EditDef later = edit(R"({"node": "0x40", "links": []})", "beta");
        std::vector<EditDef*> order3 = {&cut, &add, &later};
        const Built b3 = build(v.data(), v.size(), none, false, true, false, nullptr, &order3);
        check(list_of(b3.bytes, C, F::in).empty() && list_of(b3.bytes, C, F::out).empty(), "beta's \"links\": [] on C cuts alpha's D -> C too");
    }

    std::puts("== clients: the layout digest and what a client without Kiln would read");
    {
        const std::string game = layout_digest(v.data(), v.size());
        check(game.size() == 16, "the game's layout digest: " + game);
        EditDef cosmetic = edit(R"({"node": "0x40", "position": [1, 2], "cost": 3, "addLinks": ["0x50"], "amount": 2})", "alpha");
        std::vector<EditDef*> e1 = {&cosmetic};
        const Built b1 = build(v.data(), v.size(), none, false, true, false, nullptr, &e1);
        check(layout_digest(b1.bytes.data(), b1.bytes.size()) == game && vanilla_mismatch(v.data(), v.size(), b1.bytes.data(), b1.bytes.size()).empty(),
              "places, costs, links and values keep the layout: a client without Kiln reads the masks right");
        EditDef hide = edit(R"({"node": "0x30", "hidden": true})", "alpha");
        std::vector<EditDef*> e2 = {&hide};
        const Built b2 = build(v.data(), v.size(), none, false, true, false, nullptr, &e2);
        const std::string why = vanilla_mismatch(v.data(), v.size(), b2.bytes.data(), b2.bytes.size());
        check(layout_digest(b2.bytes.data(), b2.bytes.size()) != game && why.find("hidden") != std::string::npos, "a hidden node moves the indices: " + why);
        EditDef lvl = edit(R"({"node": "0x40", "maxLevel": 2})", "alpha");
        std::vector<EditDef*> e3 = {&lvl};
        const Built b3 = build(v.data(), v.size(), none, false, true, false, nullptr, &e3);
        check(layout_digest(b3.bytes.data(), b3.bytes.size()) != game && vanilla_mismatch(v.data(), v.size(), b3.bytes.data(), b3.bytes.size()).empty(),
              "a node given levels in a free slot: another layout for Kiln clients, still read right without Kiln");
        Def kid = node(R"({"guid": "4f307b2c-8d59-4ea6-b2f4-6cad1e8f9032", "name": "kid", "from": ["0x40"]})", "beta");
        std::vector<Def*> defs = {&kid};
        const Built b4 = build(v.data(), v.size(), defs, false, true, false);
        check(!vanilla_mismatch(v.data(), v.size(), b4.bytes.data(), b4.bytes.size()).empty(), "a native node a mod adds is past the game's nodes");
        Def entry = node(R"({"guid": "0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01", "name": "sb_start", "entry": true, "position": [9000, 4000]})", "gamma");
        std::vector<Def*> sec = {&entry};
        const Built b5 = build(v.data(), v.size(), sec, false, true, true);
        std::set<uint32_t> sh;
        for (const ShadowNode& x : b5.shadow) sh.insert(x.id);
        check(entry.shadow && vanilla_mismatch(v.data(), v.size(), b5.bytes.data(), b5.bytes.size(), &sh).empty(),
              "a mod section (shadow nodes, no mask bit) leaves a client without Kiln reading the masks right");
        check(layout_digest(b5.bytes.data(), b5.bytes.size(), &sh) != game, "but Kiln clients compare it (another tree)");
    }

    std::puts("== kiln#323: bidirectional shadow <-> native bridges, LinkDef & combined save repair");
    {
        // A mod section (sb_start -> spellblade) bridged to native node C (0x40), both via node "to" and via LinkDef.
        Def sb = node(R"({"guid": "32300001-0000-4000-8000-000000000001", "name": "sb_start", "entry": true, "position": [9000, 4000], "cost": 1})", "spellblade");
        Def sp = node(R"({"guid": "32300001-0000-4000-8000-000000000002", "name": "spellblade", "from": ["sb_start"], "cost": 2})", "spellblade");
        LinkDef bridge;
        bridge.from = "spellblade", bridge.to = "0x40", bridge.owner_id = "spellblade";
        std::vector<Def*> defs = {&sb, &sp};
        std::vector<LinkDef*> lds = {&bridge};
        const Built with_mod = build(v.data(), v.size(), defs, false, true, true, &lds);
        check(with_mod.ok && sb.shadow && sp.shadow && bridge.state == kInTree && with_mod.shadow_nodes == 2,
              "LinkDef bridging shadow node spellblade -> game node C builds cleanly as shadow");
        check(verify(v.data(), v.size(), with_mod.bytes.data(), with_mod.bytes.size(), &with_mod.edited).value("ok", false),
              "resource with shadow LinkDef bridge passes verify()");
        check(list_of(with_mod.bytes, C, F::in) == list_of(v, C, F::in) && list_of(with_mod.bytes, C, F::out) == list_of(v, C, F::out),
              "native node C's own link lists remain untouched (never pointing past index 255)");

        const repair::Graph ng = repair::make_graph(with_mod.graph);
        const repair::ShadowGraph sg = repair::make_shadow_graph(with_mod.shadow, &ng);
        check(sg.native_to_shadow.count(C) &&
                  std::find(sg.native_to_shadow.at(C).begin(), sg.native_to_shadow.at(C).end(), sp.node.id) != sg.native_to_shadow.at(C).end(),
              "ShadowGraph records the bridge spellblade <-> C");

        // Character learned A, D (natively) and C ONLY via sb_start -> spellblade (no B).
        uint32_t ids[4] = {A, D, C, 0};
        uint8_t lv[4] = {1 << 5, 1 << 5, 1 << 5, 0};
        auto has_both = [&](uint32_t sid) { return sid == sb.node.id || sid == sp.node.id; };
        auto has_none = [](uint32_t) { return false; };
        auto unrooted = [&](uint32_t sid) { return sid == sp.node.id; };

        // Join with mod present and carried gameShadow loaded: C is KEPT!
        check(repair::plan_combined(ng, &sg, true, has_both, ids, lv, 4).empty(),
              "join with mod present and carried shadow bridge keeps C");
        check(!repair::could_shadow_bridge_any(ng, &sg, true, has_both, ids, lv, 4),
              "no wait needed once carried shadow bridge is already loaded");
        // Before carried gameShadow arrives, could_shadow_bridge_any asks to wait; vanilla saves never wait.
        check(repair::could_shadow_bridge_any(ng, &sg, true, has_none, ids, lv, 4),
              "wait requested while C could be rescued by a shadow bridge in this tree");
        uint32_t vanilla_ids[4] = {A, D, 0, 0};
        uint8_t vanilla_lv[4] = {1 << 5, 1 << 5, 0, 0};
        check(!repair::could_shadow_bridge_any(ng, &sg, true, has_none, vanilla_ids, vanilla_lv, 4),
              "vanilla save with no unreached native nodes never waits");

        // Unrooted spellblade (missing sb_start) cannot bridge C.
        const repair::Plan p_unrooted = repair::plan_combined(ng, &sg, true, unrooted, ids, lv, 4);
        check(p_unrooted.strip.size() == 1 && p_unrooted.strip[0] == 2,
              "unrooted shadow node cannot keep C connected");

        // Over-budget shadow reset (empty shadow set) or fallback (bridges_enabled=false) strips ONLY C.
        const repair::Plan p_budget = repair::plan_combined(ng, &sg, true, has_none, ids, lv, 4);
        check(p_budget.strip.size() == 1 && p_budget.strip[0] == 2,
              "empty shadow table (over-budget reset) repairs out ONLY C, keeping A and D");
        const repair::Plan p_fallback = repair::plan_combined(ng, &sg, false, has_both, ids, lv, 4);
        check(p_fallback.strip.size() == 1 && p_fallback.strip[0] == 2,
              "bridges_enabled=false keeps native-only connectivity and strips ONLY C");

        // Join after mod is removed (plain vanilla resource): C repaired out, A and D stay intact.
        const Built no_mod = build(v.data(), v.size(), none, false, true, true);
        const repair::Plan p_removed = repair::plan(repair::make_graph(no_mod.graph), ids, lv, 4);
        check(p_removed.strip.size() == 1 && p_removed.strip[0] == 2,
              "mod removed: C is cleanly repaired out (points returned) and A, D stay");

        // masks_connected & list_connected: C anchored via spellblade; unlearning spellblade refused without B, allowed with B.
        auto bit_of = [&](uint32_t id) -> uint32_t { return ng.nodes[ng.at.at(id)].index; };
        uint64_t masks[4] = {};
        masks[bit_of(A) >> 6] |= uint64_t{1} << (bit_of(A) & 63);
        masks[bit_of(C) >> 6] |= uint64_t{1} << (bit_of(C) & 63);
        check(repair::masks_connected(ng, &sg, true, masks, has_both, true),
              "masks_connected accepts C anchored via sb_start -> spellblade");
        check(!repair::masks_connected(ng, &sg, true, masks, [&](uint32_t sid) { return sid == sb.node.id; }, true),
              "masks_connected refuses unlearning spellblade when C has no native path");
        check(!repair::list_connected(ng, &sg, true, ids, lv, 4, [&](uint32_t sid) { return sid == sb.node.id; }, true),
              "list_connected refuses unlearning spellblade when C has no native path");
        // Add alternate native path B: now unlearning spellblade passes!
        masks[bit_of(B) >> 6] |= uint64_t{1} << (bit_of(B) & 63);
        ids[3] = B, lv[3] = 1 << 5;
        check(repair::masks_connected(ng, &sg, true, masks, [&](uint32_t sid) { return sid == sb.node.id; }, true),
              "masks_connected allows unlearning spellblade once B provides a native path to C");
        check(repair::list_connected(ng, &sg, true, ids, lv, 4, [&](uint32_t sid) { return sid == sb.node.id; }, true),
              "list_connected allows unlearning spellblade once B provides a native path to C");
    }

    std::puts("== kiln#355: a mod's own root (a section's start at the inner ring)");
    {
        // parse: a root is never taken, so nothing about taking one is allowed on it
        auto refused = [&](const std::string& extra, const std::string& word) {
            NodeDef d;
            std::string why;
            const bool ok = parse_node(json::parse(R"({"guid": "35500000-0000-4000-8000-0000000000ff", "name": "r", "type": "Root")" + extra + "}"), &d, &why);
            check(!ok && why.find(word) != std::string::npos, "a root with " + (extra.empty() ? std::string("no position or link") : extra) + " is refused: " + why);
        };
        refused(R"(, "position": [9000, 4000], "cost": 2)", "cost");
        refused(R"(, "position": [9000, 4000], "maxLevel": 3)", "maxLevel");
        refused(R"(, "position": [9000, 4000], "entry": true)", "entry");
        refused(R"(, "position": [9000, 4000], "unlocksAbility": "0b9f6f5e-2d4f-4a43-9a43-6d3f2f8e1a01")", "unlocksAbility");
        refused(R"(, "position": [9000, 4000], "attribute": "strength")", "attribute");
        refused(R"(, "position": [9000, 4000], "amount": 5)", "amount");
        refused("", "position");
        {
            NodeDef d;
            std::string why;
            const bool ok = parse_node(json::parse(R"({"guid": "35500000-0000-4000-8000-0000000000fe", "name": "r", "type": "Root", "position": [9000, 4000], "cost": 0, "like": "0x20"})"), &d, &why);
            check(ok && d.type == kRoot && d.cost == 0 && d.max_level == 0, "a root parses with cost 0 (given or not), no levels; \"like\" is fine: " + why);
        }

        Def root = node(R"({"guid": "35500000-0000-4000-8000-000000000001", "name": "sb_root", "type": "Root", "position": [9000, 4000], "like": "0x10"})", "spellblade");
        Def first = node(R"({"guid": "35500000-0000-4000-8000-000000000002", "name": "sb_first", "from": ["sb_root"], "cost": 1})", "spellblade");
        Def edge = node(R"({"guid": "35500000-0000-4000-8000-000000000003", "name": "sb_edge", "from": ["sb_first"], "cost": 2, "maxLevel": 3})", "spellblade");
        std::vector<Def*> defs = {&root, &first, &edge};
        const Built b = build(v.data(), v.size(), defs, false, true, true);
        check(b.ok && root.state == kInTree && first.state == kInTree && edge.state == kInTree && b.shadow_nodes == 3 &&
                  root.shadow && first.shadow && edge.shadow,
              "the root and its section are three shadow nodes");
        const size_t ro = node_off(b.bytes, root.node.id);
        uint16_t cost = 99;
        if (ro) std::memcpy(&cost, b.bytes.data() + ro + F::cost, 2);
        check(ro && b.bytes[ro + F::type] == kRoot && cost == 0 && b.bytes[ro + F::max_level] == 0 && b.bytes[ro + F::level_index] == 0,
              "in the resource it is a Root (type 0) with cost 0 and no levels, like the game's roots");
        check(list_of(b.bytes, root.node.id, F::in).empty() && list_of(b.bytes, root.node.id, F::out).empty(),
              "its own link lists stay empty (the game's root walk follows a root's lists with no index bound)");
        check(list_of(b.bytes, first.node.id, F::in).size() == 1 && b.added_links == 2,
              "the link root -> sb_first is in the links and in sb_first's list; no game-root link is added");
        check(list_of(b.bytes, R, F::out) == list_of(v, R, F::out) && list_of(b.bytes, R2, F::out) == list_of(v, R2, F::out),
              "the game's roots are untouched");
        const ShadowNode *sr = nullptr, *sf = nullptr;
        for (const ShadowNode& s : b.shadow) {
            if (s.id == root.node.id) sr = &s;
            if (s.id == first.node.id) sf = &s;
        }
        check(sr && sr->root && sr->cost == 0 && sr->max_level == 0 && has(sr->to, first.node.id), "the shadow table marks it a root");
        check(sf && !sf->root && sf->from.size() == 1 && sf->from[0].first == root.node.id && sf->from[0].second,
              "sb_first hangs on it as on a root: open from the start");
        json vr = verify(v.data(), v.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>(), "verify: " + vr.dump());
        {
            // a forged resource whose mod root lists sb_first's link: verify refuses it
            std::vector<uint8_t> forged = b.bytes;
            const size_t fo = node_off(forged, first.node.id);
            const size_t list_at = fo + F::in + static_cast<int32_t>(r32(forged, fo + F::in));
            w32(forged, ro + F::out, static_cast<uint32_t>(static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(ro + F::out))));
            w32(forged, ro + F::out + 4, 1);
            const json fr = verify(v.data(), v.size(), forged.data(), forged.size(), &b.edited);
            check(!fr["ok"].get<bool>() && fr.dump().find("added root") != std::string::npos, "verify refuses links in a root's own lists");
        }
        std::vector<Def*> reversed = {&edge, &first, &root};
        check(build(v.data(), v.size(), reversed, false, true, true).bytes == b.bytes, "load order does not change the built resource");

        // an entry linked with a mod's root starts there: no line to the nearest game root
        Def e_from = node(R"({"guid": "35500000-0000-4000-8000-000000000004", "name": "sb_entry", "entry": true, "from": ["sb_root"], "cost": 1})", "spellblade");
        std::vector<Def*> with_entry = {&root, &e_from};
        Built be = build(v.data(), v.size(), with_entry, false, true, true);
        check(e_from.state == kInTree && e_from.shadow && be.added_links == 1, "an entry from a mod's root gets no game-root link");
        e_from.node.from.clear();
        e_from.node.to = {"sb_root"};
        be = build(v.data(), v.size(), with_entry, false, true, true);
        check(e_from.state == kInTree && be.added_links == 1, "nor one linked to it the other way");

        // no shadow table: the root and what hangs only on it are refused, by name
        const Built off = build(v.data(), v.size(), defs, false, true, false);
        check(root.state == kError && root.error.find("mod's root") != std::string::npos && first.state == kError &&
                  first.error.find("hangs only on") != std::string::npos && off.bytes == v,
              "without the shadow table a root is refused: " + root.error);

        // no Kiln limit on roots: 40 mods' roots (past the page's 32 root slots) all build
        std::vector<Def> many(40);
        std::vector<Def*> many_defs;
        for (int i = 0; i < 40; ++i) {
            char text[200];
            std::snprintf(text, sizeof text, R"({"guid": "35500000-0000-4000-8000-0000000001%02x", "name": "root_%d", "type": "Root", "position": [%d, 6000]})",
                          i, i, 9000 + 100 * i);
            many[i] = node(text, "mod" + std::to_string(i));
            many_defs.push_back(&many[i]);
        }
        const Built bm = build(v.data(), v.size(), many_defs, false, true, true);
        check(std::all_of(many.begin(), many.end(), [](const Def& d) { return d.state == kInTree && d.shadow; }) && bm.shadow_nodes == 40 &&
                  verify(v.data(), v.size(), bm.bytes.data(), bm.bytes.size(), &bm.edited).value("ok", false),
              "40 roots of 40 mods build and verify (Kiln sets no limit)");
        uint32_t vanilla_roots = 0;
        for (const RepairNode& r : native_graph(v.data(), v.size())) vanilla_roots += r.type == kRoot ? 1u : 0u;
        check(vanilla_roots > 0 && bm.roots() == vanilla_roots + 40 && b.roots() == vanilla_roots + 1,
              "the build counts its roots, the game's and mods' (the SKILLS page's 32-root note)");

        // a root linked with a game node: a bridge from a node every player has (kiln#323 rules)
        Def rc = node(R"({"guid": "35500000-0000-4000-8000-000000000005", "name": "sb_root2", "type": "Root", "position": [9000, 4200], "to": ["0x40"]})", "spellblade");
        std::vector<Def*> bridged = {&root, &first, &edge, &rc};
        const Built bb = build(v.data(), v.size(), bridged, false, true, true);
        check(rc.state == kInTree && rc.shadow && list_of(bb.bytes, C, F::in) == list_of(v, C, F::in) &&
                  list_of(bb.bytes, rc.node.id, F::out).empty(),
              "root -> C stays out of both own lists");
        vr = verify(v.data(), v.size(), bb.bytes.data(), bb.bytes.size(), &bb.edited);
        check(vr["ok"].get<bool>(), "verify: " + vr.dump());
        const repair::Graph ng = repair::make_graph(bb.graph);
        const repair::ShadowGraph sg = repair::make_shadow_graph(bb.shadow, &ng);
        check(sg.root_bridges && sg.native_to_shadow.count(C) && has(sg.native_to_shadow.at(C), rc.node.id) &&
                  sg.nodes.at(root.node.id).shadow_adj.empty() && sg.nodes.at(first.node.id).has_root,
              "the shadow graph: a root bridge to C; sb_first has a root; the root has no shadow neighbours");
        uint32_t ids[2] = {A, C};
        uint8_t lv[2] = {1 << 5, 1 << 5};
        auto has_none = [](uint32_t) { return false; };
        check(repair::plan_combined(ng, &sg, true, has_none, ids, lv, 2).empty(), "join: C taken through the root's bridge is kept, nothing taken in the section");
        check(!repair::could_shadow_bridge_any(ng, &sg, true, has_none, ids, lv, 2), "and the join never waits for it");
        const repair::Plan p_off = repair::plan_combined(ng, &sg, false, has_none, ids, lv, 2);
        check(p_off.strip.size() == 1 && p_off.strip[0] == 1, "bridges off: only C goes (points back)");
        const repair::Plan p_removed = repair::plan(repair::make_graph(build(v.data(), v.size(), none, false, true, true).graph), ids, lv, 2);
        check(p_removed.strip.size() == 1 && p_removed.strip[0] == 1, "mod removed: only C goes (points back), A stays");
        auto bit_of = [&](uint32_t id) -> uint32_t { return ng.nodes[ng.at.at(id)].index; };
        uint64_t masks[4] = {};
        masks[bit_of(A) >> 6] |= uint64_t{1} << (bit_of(A) & 63);
        masks[bit_of(C) >> 6] |= uint64_t{1} << (bit_of(C) & 63);
        check(repair::masks_connected(ng, &sg, true, masks, has_none, true), "unlearn check: C hangs on the root");
        check(repair::masks_connected(ng, &sg, true, masks, [&](uint32_t s) { return s == first.node.id; }, true),
              "sb_first taken alone is linked (it hangs on the root)");
        check(!repair::masks_connected(ng, &sg, true, masks, [&](uint32_t s) { return s == edge.node.id; }, true),
              "sb_edge without sb_first is not");
        check(repair::masks_connected(ng, &sg, true, masks, [&](uint32_t s) { return s == edge.node.id || s == first.node.id; }, true),
              "sb_edge with sb_first is");
    }

    std::puts("== a game tree another mod made bigger than 256 nodes (kiln#395)");
    {
        // 310 game nodes in one chain, each with its own name, text and icon tags; the ones past position 255 levelled at
        // level slot 255; an attribute node with configs past position 255
        constexpr uint32_t kBase = 310, kFirst = 0x10000, kCfgNode = 300;
        const size_t links = 16 + kBase * kNode, lists = links + (kBase - 1) * kLink, cfg = lists + 2 * (kBase - 1) * 4;
        std::vector<uint8_t> big(cfg + 2 * 12 + 0x50 + 0x5c + 8, 0);
        blob(big, 0, 16, kBase), blob(big, 8, links, kBase - 1);
        size_t at = lists;
        for (uint32_t i = 0; i < kBase; ++i) {
            const size_t n = 16 + i * kNode;
            w32(big, n + F::id, kFirst + i);
            big[n + F::type] = i == 0 ? kRoot : static_cast<uint8_t>(1 + i % 3);
            big[n + F::cls] = static_cast<uint8_t>(i % 4);
            const float x = 100.0f * static_cast<float>(i), y = 50.0f;
            std::memcpy(big.data() + n + F::pos, &x, 4), std::memcpy(big.data() + n + F::pos + 4, &y, 4);
            w32(big, n + F::name, 0xa0000000u + i), w32(big, n + F::desc, 0xb0000000u + i), w32(big, n + F::perlvl, 0xc0000000u + i);
            w32(big, n + F::ability_id, 0xd0000000u + i), w32(big, n + F::icon_in, 0xe0000000u + i), w32(big, n + F::icon_act, 0xf0000000u + i);
            const uint16_t cost = static_cast<uint16_t>(1 + i % 3);
            std::memcpy(big.data() + n + F::cost, &cost, 2);
            if (i >= 256 && i % 4 == 0) big[n + F::max_level] = 3, big[n + F::level_index] = 255;
            if (i) {
                const size_t l = links + (i - 1) * kLink;
                w32(big, l, 0x20000 + i), w32(big, l + 4, kFirst + i - 1), w32(big, l + 8, kFirst + i);
                w32(big, at, 0x20000 + i), blob(big, n + F::in, at, 1), at += 4;
            }
            if (i + 1 < kBase) w32(big, at, 0x20000 + i + 1), blob(big, n + F::out, at, 1), at += 4;
        }
        const size_t h = cfg, p1 = cfg + 24, p2 = p1 + 0x50, cn = 16 + kCfgNode * kNode;
        w32(big, h, 0x7319886bu), w32(big, h + 4, static_cast<uint32_t>(p1 - (h + 4))), w32(big, h + 8, 0x50);
        w32(big, h + 12, kCfgAttributeRef), w32(big, h + 16, static_cast<uint32_t>(p2 - (h + 16))), w32(big, h + 20, 0x5c);
        w32(big, p1 + 0x24, kConfigAmount), w32(big, p1 + 0x4c, 1);
        w32(big, p2 + 0x24, kConfigAttribute), std::memcpy(big.data() + p2 + 0x4c, kInt, 16);
        big[cn + F::type] = kAttribute, std::memcpy(big.data() + cn + F::impact, kAttributeProgram, 16);
        blob(big, cn + F::cfg_simple, h, 2);

        // the Kiln mod: 23 nodes (one also hangs on a game node past 255), and an edit of another game node past 255
        std::vector<Def> mod = section_of(23, {{3, kFirst + 270}}, "kiln");
        std::vector<Def*> defs;
        for (Def& d : mod) defs.push_back(&d);
        constexpr uint32_t kEdited = kFirst + 280;
        EditDef rename = edit(R"({"node":"0x10118","displayName":"Overflow","description":"Past the first 256."})", "kiln");
        std::vector<EditDef*> eds{&rename};
        Built b = build(big.data(), big.size(), defs, false, true, true, nullptr, &eds);
        const bool all_in = std::all_of(mod.begin(), mod.end(), [](const Def& d) { return d.state == kInTree && d.shadow; });
        check(all_in && b.shadow.size() == 23 && r32(b.bytes, 4) == kBase + 23 && rename.state == kInTree,
              "333 nodes: the 23 mod nodes are shadow nodes, the edit is in");
        check(b.level_max == 255 && b.free_levels == 0, "the game's nodes keep level slot 255; no slot is free for Kiln's");

        // every game node past 255 (and below): the same position in the tree, the same 140 bytes but the list headers
        // (which move) and the edited node's text tags; every list and config array reads the same
        const size_t nodes = static_cast<size_t>(static_cast<int32_t>(r32(b.bytes, 0)));
        uint8_t g[16];
        edit_guid(kEdited, g);
        uint32_t changed = 0, lists_changed = 0;
        for (uint32_t i = 0; i < kBase; ++i) {
            const size_t so = 16 + i * kNode, no = nodes + i * kNode;
            std::vector<uint8_t> a(big.begin() + so, big.begin() + so + kNode), c(b.bytes.begin() + no, b.bytes.begin() + no + kNode);
            if (kFirst + i == kEdited) {
                if (r32(c, F::name) != text_tag(g, 0) || r32(c, F::desc) != text_tag(g, 1)) ++changed;
                for (size_t f : {F::name, F::desc, F::perlvl}) w32(a, f, 0), w32(c, f, 0);
            }
            for (size_t f : F::kBlobArrays) {
                const uint32_t want_n = r32(big, so + f + 4), got_n = r32(b.bytes, no + f + 4);
                const size_t want = so + f + static_cast<int32_t>(r32(big, so + f)), got = no + f + static_cast<int32_t>(r32(b.bytes, no + f));
                // no list grows: the mod's link from node 270 stays out of that game node's own list (kiln#355)
                if (got_n != want_n || (want_n && got != want)) ++lists_changed;
                w32(a, f, 0), w32(a, f + 4, 0), w32(c, f, 0), w32(c, f + 4, 0);
            }
            if (a != c) ++changed;
        }
        check(changed == 0, "every game node keeps its icons, texts and level data byte for byte (" + std::to_string(changed) + " differ)");
        check(lists_changed == 0, "every game node's lists and configs still point at its own data");
        check(std::equal(big.begin() + 16, big.end(), b.bytes.begin() + 16), "the game's own bytes are unchanged");
        check(b.edit_texts.size() == 1 && b.edit_texts[0].first == kEdited, "the edited node past 255 is named by the edit's text");
        check(repair::make_graph(b.graph).unseen && repair::make_graph(native_graph(big.data(), big.size())).unseen,
              "the login guard's graph says that some learned nodes can't be seen (positions past 255)");
        check(!repair::make_graph(native_graph(v.data(), v.size())).unseen, "and not for a game tree of 256 nodes or fewer");
        const json vr = verify(big.data(), big.size(), b.bytes.data(), b.bytes.size(), &b.edited);
        check(vr["ok"].get<bool>(), "verify: " + vr.dump());
    }

    std::puts("== the check says \"not linked\": only the unlinked nodes go, not the whole tree (kiln#395)");
    {
        // the report: 59 learned, 11 of them loose under the new links. 4 are loose whatever the nodes past position 255 are (a chain on
        // nothing), 7 hang on such a node (FAR, on the root) that nobody has learned.
        constexpr uint32_t kRootId = 1, kFar = 900, kBridged = 400, kShadow = 0x5001;
        std::vector<RepairNode> nodes{{kRootId, kRoot, 0, 0, {}}};
        std::vector<uint32_t> good, certain, unclear;
        auto chain = [&](std::vector<uint32_t>& out, uint32_t first, int count, uint32_t from) {
            for (int i = 0; i < count; ++i) {
                const uint32_t id = first + static_cast<uint32_t>(i), index = static_cast<uint32_t>(nodes.size());
                nodes.push_back({id, kPassive, 0, index, {}});
                if (from) nodes.back().links.push_back(from);
                for (RepairNode& n : nodes)
                    if (n.id == from) n.links.push_back(id);
                out.push_back(id), from = id;
            }
        };
        chain(good, 100, 48, kRootId);
        chain(certain, 200, 4, 0);
        nodes.push_back({kFar, kPassive, 0, 300, {kRootId}});
        nodes[0].links.push_back(kFar);
        chain(unclear, 300, 7, kFar);
        // and a game node only a Kiln shadow node (learned, on the root) links to the rest
        nodes.push_back({kBridged, kPassive, 0, 70, {}});
        const repair::Graph g = repair::make_graph(nodes);
        ShadowNode s{};
        s.id = kShadow, s.cost = 1, s.index = 301, s.from = {{kRootId, true}}, s.to = {kBridged};
        const repair::ShadowGraph sg = repair::make_shadow_graph({s}, &g);
        std::vector<uint32_t> list = good;
        list.insert(list.end(), certain.begin(), certain.end());
        list.insert(list.end(), unclear.begin(), unclear.end());
        auto sorted = [](std::vector<uint32_t> x) {
            std::sort(x.begin(), x.end());
            return x;
        };
        check(list.size() == 59 && g.unseen, "59 learned nodes on a tree with a node past position 255");

        int asked = 0;
        const Join j = join_check(g, nullptr, list, [&](const std::vector<uint32_t>& l) { return ++asked, walk_says_linked(g, l); });
        check(j.passed && j.rescues == 1 && asked == 2 && sorted(j.left) == sorted(good),
              "4 certain go before the check, its \"no\" takes the 7 unclear: 48 stay (rescues " + std::to_string(j.rescues) + ", left " +
                  std::to_string(j.left.size()) + ")");

        // the same list, and FAR is learned in the other mod's own store: its check says yes, so nothing is taken out
        std::vector<uint32_t> held = good;
        held.insert(held.end(), unclear.begin(), unclear.end());
        const Join j2 = join_check(g, nullptr, held, [&](const std::vector<uint32_t>& l) { return walk_says_linked(g, l, {kFar}); });
        check(j2.passed && j2.rescues == 0 && sorted(j2.left) == sorted(held), "a learned node past 255 holds them: nothing is taken out");

        // another mod's check that knows no Kiln bridge: first the list's own cut-off (the 7), then the game's own walk (the bridged one)
        std::vector<uint32_t> with_bridge = list;
        with_bridge.push_back(kBridged);
        const Join j3 = join_check(g, &sg, with_bridge, [&](const std::vector<uint32_t>& l) { return walk_says_linked(g, l); });
        check(j3.passed && j3.rescues == 2 && sorted(j3.left) == sorted(good),
              "a check that ignores Kiln's bridges: the second plan takes the bridged node, the rest stays (rescues " +
                  std::to_string(j3.rescues) + ")");

        // a check that says no whatever the list holds: each rescue takes out at least one node, so it ends and the "no" stands
        int calls = 0;
        const Join j4 = join_check(g, &sg, with_bridge, [&](const std::vector<uint32_t>&) { return ++calls, false; });
        check(!j4.passed && j4.rescues == 2 && calls == 3 && sorted(j4.left) == sorted(good),
              "a check that always says no: it ends after " + std::to_string(calls) + " checks, and the \"no\" stands");
        calls = 0;
        const Join j5 = join_check(g, &sg, good, [&](const std::vector<uint32_t>&) { return ++calls, false; });
        check(!j5.passed && j5.rescues == 0 && calls == 1 && sorted(j5.left) == sorted(good),
              "a list with nothing unlinked and a \"no\": nothing is written");

        // another mod that puts the taken nodes back before every check: the join must not wait for ever
        repair::RescueRounds rounds;
        int rescued = 0;
        while (rescued < 100 && rounds.next(0x1000, 5'000 + static_cast<uint64_t>(rescued) * 50)) ++rescued;
        check(rescued == repair::RescueRounds::kMax, "nodes that come back before every check: the \"no\" stands after " + std::to_string(rescued) + " rounds");
        check(rounds.next(0x2000, 5'300) && rounds.next(0x1000, 15'000), "another list, and the same place for a later player, have rounds of their own");

        // a tree of 256 nodes or fewer (no FAR, no bridge) that passes: nothing changes
        std::vector<RepairNode> small_nodes(nodes.begin(), nodes.begin() + 49);  // the root and the 48
        for (RepairNode& n : small_nodes) std::erase(n.links, kFar);
        const repair::Graph small = repair::make_graph(small_nodes);
        const std::vector<uint8_t> lv(good.size(), 1 << 5);
        const repair::Plan listed = repair::plan(small, good.data(), lv.data(), static_cast<int>(good.size()), false);
        check(!small.unseen && repair::rescue_plan(small, listed, good.data(), lv.data(), static_cast<int>(good.size())).empty(),
              "a tree of 256 nodes or fewer: nothing to rescue");
        const Join j6 = join_check(small, nullptr, good, [&](const std::vector<uint32_t>& l) { return walk_says_linked(small, l); });
        check(j6.passed && j6.rescues == 0 && sorted(j6.left) == sorted(good), "and its join changes nothing");
    }

    std::puts("== an edit of the description alone keeps the node's name (kiln#395 review)");
    {
        std::vector<uint8_t> named = v;  // the game's texts of A
        const size_t an = 16 + 1 * kNode;
        w32(named, an + F::name, 0xa1), w32(named, an + F::desc, 0xb1), w32(named, an + F::perlvl, 0xc1);
        auto tags = [&](const char* js, uint32_t out[3], EditDef* e) {
            *e = edit(js, "kiln");
            std::vector<EditDef*> eds{e};
            Built b = build(named.data(), named.size(), none, false, true, false, nullptr, &eds);
            const size_t nodes = static_cast<size_t>(static_cast<int32_t>(r32(b.bytes, 0)));
            for (uint32_t i = 0; i < b.vanilla_nodes; ++i)
                if (r32(b.bytes, nodes + i * kNode + F::id) == A)
                    for (int s = 0; s < 3; ++s) out[s] = r32(b.bytes, nodes + i * kNode + (s == 0 ? F::name : s == 1 ? F::desc : F::perlvl));
            return e->state == kInTree;
        };
        uint32_t got[3] = {};
        uint8_t g[16];
        edit_guid(A, g);
        EditDef e;
        const std::string node = "{\"node\":\"" + hex32(A) + "\",";
        check(tags((node + "\"cost\":2}").c_str(), got, &e) && got[0] == 0xa1 && got[1] == 0xb1 && got[2] == 0xc1, "an edit without texts: the game's tags");
        check(tags((node + "\"description\":\"Only this.\"}").c_str(), got, &e) && got[0] == 0xa1 && got[1] == text_tag(g, 1),
              "\"description\" alone: the game's name tag, Kiln's description tag");
        check(e.tag[0] == 0xa1 && e.tag[1] == text_tag(g, 1), "the edit's own row names the tags the node has");
        check(tags((node + "\"texts\":{\"en\":{\"name\":\"\",\"description\":\"Only this.\"}}}").c_str(), got, &e) && got[0] == 0xa1,
              "an empty name is no name");
        check(tags((node + "\"displayName\":\"New\",\"description\":\"Both.\"}").c_str(), got, &e) && got[0] == text_tag(g, 0) && got[1] == text_tag(g, 1),
              "with a name: both are Kiln's");
    }

    std::puts("== base_tree_snapshot (kiln#389)");
    {
        const json snap = base_tree_snapshot(v.data(), v.size());
        check(!snap.contains("error"), "base_tree_snapshot parses without error");
        check(snap["nodes"].is_array() && snap["nodes"].size() == 7, "snapshot lists all 7 nodes");
        check(snap["links"].is_array() && snap["links"].size() == 5, "snapshot lists all 5 links");
        check(snap["roots"].is_array() && snap["roots"].size() == 2, "snapshot lists both root start points");
        check(snap["nodes"][0]["id"] == hex32(R) && snap["nodes"][0]["isRoot"] == true && snap["nodes"][0]["type"] == "Root",
              "first node is Root R");
        check(snap["nodes"][1]["id"] == hex32(A) && snap["nodes"][1]["maxLevel"] == 3 && snap["nodes"][1]["levelIndex"] == 0,
              "node A carries level metadata");
    }

    std::puts("== named point pool field (kiln#393)");
    {
        NodeDef nd;
        std::string why;
        const json nj = json::parse(R"({"guid":"11111111-2222-3333-4444-555555555555","name":"util.node","from":["0x00000001"],"cost":2,"pool":"utility"})");
        check(parse_node(nj, &nd, &why) && nd.pool == "utility", "parse_node accepts \"pool\" string");
        EditDef ed;
        const json ej = json::parse(R"({"node":"0x0000000a","pool":"utility"})");
        check(parse_edit(ej, &ed, &why) && ed.has_pool && ed.pool == "utility", "parse_edit accepts \"pool\" string");
        EditDef ed_clear;
        check(parse_edit(json::parse(R"({"node":"0x0000000a","pool":null})"), &ed_clear, &why) && ed_clear.has_pool && ed_clear.pool.empty(),
              "parse_edit accepts \"pool\": null to clear back to vanilla points");
        EditDef ed_bad;
        check(!parse_edit(json::parse(R"({"node":"0x0000000a","pool":42})"), &ed_bad, &why), "parse_edit rejects non-string \"pool\"");
    }

    std::puts("== nothing to do");
    {
        Built b = build(v.data(), v.size(), none, false, true, false, nullptr, nullptr);
        check(b.bytes == v && !b.repair, "no definitions, no edits: the game's bytes");
    }
    std::printf("tree edits: %d failed\n", failures);
    return failures ? 1 : 0;
}
