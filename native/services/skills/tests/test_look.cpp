// SPDX-License-Identifier: MIT
// kiln.skills look (kiln#283): look_logic.h on the host against the game's own twelve spec labels (client 27234833's UI
// bundle, decoded read-only: docs/re/game-ui.md) and made-up trees: label definitions, the rows the page draws, their
// canvas points, the class colours, node colours and sections; and tree.cpp's "color" on node definitions and edits.
//   look_test.sh builds and runs it (with --vanilla: the game alone, which must fail the checks a mod's labels need).
#include <algorithm>
#include <climits>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <tuple>
#include <vector>

#include "look_logic.h"
#include "look_near.h"
#include "tree.h"
#include "game_functions/skills.g.h"

using namespace kiln::skills;
using namespace kiln::skills::look;

namespace {
int failures = 0;
bool vanilla = false;  // --vanilla: no mod definitions reach the page (the game alone)
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}
json J(const char* s) { return json::parse(s); }

// The game's labels (UiSkillTreeClassHint rows of client 27234833's menu.skilltree.classHints), in the game's order:
// GUID bytes, direction, distance, colour, intensity; all primary.
struct GameRow {
    const char* guid;  // the 16 bytes, memory order
    uint32_t tag;
    const char* name;
    int32_t dir;
    float dist;
    uint32_t color;
    float intensity;
};
const GameRow kGame[12] = {
    {"6e96715eeac9a040aa946fce6b40aa1e", 0x1b1c2cd3, "Survivor", 225, 1800, 0xff2cb667, 0.7f},
    {"8c21bfd705d74942b3ec8ed232a6ed8c", 0x5c030681, "Beastmaster", 255, 1700, 0xff2cb667, 1.0f},
    {"1e9a980528f0b44087c5475577b34332", 0x8fb8af89, "Ranger", 285, 1850, 0xff2cb667, 1.0f},
    {"cf768de69c96184a83f27f9ab50eff4d", 0x921b2acc, "Assassin", 315, 1900, 0xff2cb667, 1.0f},
    {"3e025de93b8277469d549827d9d0cd68", 0x862785d7, "Trickster", 345, 1650, 0xffd58840, 0.7f},
    {"1169a60ca485354486f6a5ba11637264", 0x65c29ce6, "Wizard", 15, 1900, 0xffd58840, 1.0f},
    {"6026d53e5d8a3c4ca5178de8c3e07be4", 0x423de6b6, "Healer", 45, 1600, 0xffd58840, 1.0f},
    {"9f6a1c232d81bc4fadca9104b1a7bf6c", 0xd29d208f, "Battlemage", 75, 1500, 0xffd58840, 0.7f},
    {"a4dc12be752c1d4885dc0b711c997ba2", 0xe398c51e, "Tank", 105, 1750, 0xff4c4cc9, 0.7f},
    {"9576d53b35b72d4babc81baec95fa979", 0xe16231ce, "Warrior", 135, 1850, 0xff4c4cc9, 0.7f},
    {"53682d07439ba74bb93f398891f47f22", 0x5f836483, "Barbarian", 165, 2100, 0xff4c4cc9, 0.7f},
    {"befb971c3126184aa9014c28df62675a", 0xbff96bd6, "Athlete", 195, 1800, 0xff4c4cc9, 0.7f},
};
// the key colours by class (Warrior, Mage, Ranger, Neutral) and the geometry (8000 x 8000 canvas, centre ring 837)
const UiColor kKeys[4] = {{0xff2f2fbf, 1.0f}, {0xffd58840, 1.0f}, {0xff2cb667, 1.0f}, {0xff00b1ff, 1.0f}};
const Geometry kGeo{4000.0f, 4000.0f, 837.0f};
// the measured row layout (sigdb skills/hint.*: 27054636 .. 27234833)
HintLayout layout() {
    HintLayout L;
    L.size = 36, L.label = 0, L.primary = 0x10, L.color = 0x14, L.direction = 0x1c, L.distance = 0x20;
    return L;
}

std::vector<Hint> game_hints() {
    std::vector<Hint> out;
    for (const GameRow& r : kGame) {
        Hint h;
        for (int i = 0; i < 16; ++i) h.label[i] = static_cast<uint8_t>(std::stoi(std::string(r.guid + 2 * i, 2), nullptr, 16));
        h.primary = true;
        h.color = UiColor{r.color, r.intensity};
        h.direction = r.dir;
        h.distance = r.dist;
        out.push_back(h);
    }
    return out;
}

LabelDef label(const char* js, const char* mod, uint64_t seq, std::string* why = nullptr) {
    LabelDef d;
    std::string w;
    const bool ok = parse_label(J(js), &d, &w);
    if (why) *why = ok ? "" : w;
    d.owner_id = mod, d.source = "test", d.seq = seq;
    label_guid(mod, d.game ? hex32(d.target_tag) : d.name, d.guid);  // as the service (skills.cpp load_labels)
    return d;
}

bool near(float a, float b, float eps) { return std::fabs(a - b) <= eps; }

const Drawn* find_tag(const Outcome& o, uint32_t game_tag) {
    for (const Drawn& d : o.drawn)
        if (d.game && d.game_tag == game_tag) return &d;
    return nullptr;
}

void colors() {
    std::printf("== colours\n");
    uint32_t v = 0;
    bool a = false;
    check(parse_hex("#ff8000", &v, &a) && v == 0xff0080ffu && !a, "#ff8000 is 0xff0080ff (0xAABBGGRR), no alpha given");
    check(parse_hex("#ff800040", &v, &a) && v == 0x400080ffu && a, "#ff800040 keeps its alpha 0x40");
    check(!parse_hex("ff8000", &v, &a) && !parse_hex("#ff80", &v, &a) && !parse_hex("#gg8000", &v, &a), "malformed colours are refused");
    check(hex_of(0xff0080ffu) == "#ff8000ff", "hex_of writes #rrggbbaa");
    const UiColor idle{0x80795b3e, 1.0f};
    Paint p;
    p.set = true, p.abgr = 0xff0080ff;
    const UiColor q = paint(idle, p);
    check(q.value == 0x800080ffu && q.intensity == 1.0f, "a colour without alpha keeps the game's alpha (0x80) and intensity");
    p.has_alpha = true, p.abgr = 0x400080ff;
    check(paint(idle, p).value == 0x400080ffu, "a colour with alpha replaces it");
    NodeColor c;
    std::string why;
    check(parse_node_color(J("\"#ff8000\""), &c, &why) && c.idle.set && c.activated.set && c.key.set, "\"color\": \"#rrggbb\" sets glow and card");
    check(parse_node_color(J("{\"activated\": \"#00ff00\"}"), &c, &why) && !c.idle.set && c.activated.set && !c.key.set,
          "\"color\": {\"activated\"} sets only the lit glow");
    check(!parse_node_color(J("{\"fill\": \"#00ff00\"}"), &c, &why) && why.find("fill") != std::string::npos, "an unknown colour part is refused");
    check(!parse_node_color(J("12"), &c, &why), "a number is not a colour");
    check(color_json(NodeColor{p, p, p}) == json("#ff800040"), "one colour writes back as its string");
}

void sections() {
    std::printf("== node colours and sections\n");
    // entry E (Kiln, coloured) -> K1 -> K2 (own colour) -> K3; K1 -> G (a game node) -> K4 (Kiln, reached only through G);
    // entry F (Kiln, coloured) -> K5 -> K1 (K5 is one step from F, two from E: F's; K3 is three from E, four from F: E's)
    const uint32_t E = 1, K1 = 2, K2 = 3, K3 = 4, G = 5, K4 = 6, F = 7, K5 = 8, X = 9;
    std::string why;
    NodeColor red, blue, green, game;
    parse_node_color(J("\"#ff0000\""), &red, &why);
    parse_node_color(J("\"#0000ff\""), &blue, &why);
    parse_node_color(J("\"#00ff00\""), &green, &why);
    parse_node_color(J("{\"key\": \"#ffffff\"}"), &game, &why);
    std::unordered_map<uint32_t, std::vector<uint32_t>> links = {
        {E, {K1}}, {K1, {E, K2, G, K5}}, {K2, {K1, K3}}, {K3, {K2}}, {G, {K1, K4}}, {K4, {G}}, {F, {K5}}, {K5, {F, K1}}};
    const std::set<uint32_t> kiln = {E, K1, K2, K3, K4, F, K5};
    auto out = node_colors({{E, red}, {K2, green}, {F, blue}, {X, game}}, {E, F}, kiln, links);
    check(out.count(E) && out[E] == red && out.count(K1) && out[K1] == red, "an entry's colour is its section's (K1)");
    check(out[K2] == green, "a node's own colour wins over its section's");
    check(out[K3] == red, "the section goes on through a node with its own colour (K3 takes the entry's)");
    check(out[K5] == blue, "a node two sections reach takes the nearer entry's");
    check(!out.count(G), "a game node never takes a section's colour");
    check(!out.count(K4), "a section does not reach through a game node");
    check(out.count(X) && out[X] == game, "a game node's own colour (an edit) stands");
    auto none = node_colors({{K1, red}}, {K1}, {K1, K2}, {{K1, {K2}}});
    check(none.count(K2), "an entry is any node listed as one (the service lists defined entries)");
    auto plain = node_colors({}, {E}, kiln, links);
    check(plain.empty(), "an entry without a colour colours nothing");
    const auto incoming = node_colors<Paint>({{E, blue.key}, {K2, green.idle}, {K2, red.idle}}, {E, F}, kiln, links);
    check(incoming.at(K1).abgr == blue.key.abgr && incoming.at(K2).abgr == red.idle.abgr && !incoming.count(G),
          "link tints inherit independently, the last edit wins, and a game node does not inherit");
    // Entry F tinted only for links while E is tinted only for node glow: union entry list {E, F} keeps them independent.
    const auto f_only = node_colors<Paint>({{F, green.idle}}, {E, F}, kiln, links);
    check(f_only.at(K5).abgr == green.idle.abgr && f_only.at(K1).abgr == green.idle.abgr && f_only.at(E).abgr == green.idle.abgr &&
          !f_only.count(G) && !f_only.count(K4),
          "a link-only entry spreads through the Kiln section when another entry only has a node colour");
}

void link_draw() {
    using Tap = kiln::gate::functions::skills::treePageDrawLink::tap_linkStyle;
    const LinkLayout l{128, 80, 0, 256, 0xf248, 80, 24, 64};
    std::vector<uint8_t> page(128 + 256 * 80), bundle(0xf248 + 3 * 80, 0x55);
    const uintptr_t p = reinterpret_cast<uintptr_t>(page.data()), b = reinterpret_cast<uintptr_t>(bundle.data());
    auto slot = [&](int index) { return p + 128 + index * 80; };
    const uint32_t src = 0xabc, dest = 0x123;
    for (int i : {0, 253}) std::memcpy(reinterpret_cast<void*>(slot(i)), &src, 4);
    for (int i : {1, 254}) std::memcpy(reinterpret_cast<void*>(slot(i)), &dest, 4);
    const auto before = page;
    Paint purple, yellow;
    check(parse_paint("#aabbcc", &purple) && parse_paint("#ff990010", &yellow), "parse RGB and RGBA tints");
    LinkColors colors{{src, yellow}, {dest, purple}};
    LinkStyle scratch{};
    auto read = [](uintptr_t a, void* out, size_t n) { std::memcpy(out, reinterpret_cast<void*>(a), n); return true; };
    auto draw = [&](uintptr_t entry, uintptr_t style, const LinkColors& tints) {
        KilnRegisters regs{};
        regs.rdi = p, regs.rsi = entry, regs.rdx = style, regs.rcx = 1234;
        auto ev = Tap::ModifyEvent::from_regs_(&regs, 0);
        check(tint_link(ev, l, b, tints, scratch, read), "the selected style and entry can be read");
        ev.flush_(&regs);
        check(regs.rdi == p && regs.rsi == entry && regs.rcx == 1234, "only the call's style argument can change");
        return static_cast<uintptr_t>(regs.rdx);
    };
    auto style = b + l.configs;
    for (int i = 0; i < 3; ++i) {
        auto* row = bundle.data() + l.configs + i * l.size;
        row[27] = static_cast<uint8_t>(0x70 + i);
        row[67] = static_cast<uint8_t>(0x40 + i);
        const auto orig = bundle;
        for (int to : {1, 254}) {
            check(draw(slot(to), style + i * 80, colors) == reinterpret_cast<uintptr_t>(scratch.bytes),
                  "the real tap selects an incoming tint on normal and overflow destinations");
            std::vector<uint8_t> wanted(row, row + 80);
            for (size_t off : {24, 64}) std::memcpy(wanted.data() + off, "\xaa\xbb\xcc", 3);
            check(!std::memcmp(wanted.data(), scratch.bytes, 80), "only core and glow RGB change, preserving state alpha and intensity");
        }
        check(bundle == orig && page == before, "no bundle or page write");
    }
    check(draw(slot(0), style, colors) == reinterpret_cast<uintptr_t>(scratch.bytes) && scratch.bytes[27] == 0x10 &&
          scratch.bytes[67] == 0x10 && scratch.bytes[24] == 0xff, "reversing the link selects the other endpoint and explicit alpha");
    check(draw(slot(1), style, {}) == style && draw(slot(2), style, colors) == style, "cleared and unknown destinations keep the game style");
    check(draw(slot(1), style + 1, colors) == style + 1 && draw(slot(1), style + 240, colors) == style + 240,
          "foreign and misaligned style pointers are left alone");
    check(draw(slot(256), style, colors) == style && draw(slot(1) + 1, style, colors) == style, "no read outside or between entries");
    KilnRegisters regs{};
    regs.rdi = p, regs.rsi = slot(1), regs.rdx = style;
    auto ev = Tap::ModifyEvent::from_regs_(&regs, 0);
    check(!tint_link(ev, l, b, colors, scratch, [](uintptr_t, void*, size_t) { return false; }) &&
          reinterpret_cast<uintptr_t>(ev.style) == style, "a failed read is reported without redirecting the call");
    // Entry id read succeeds (node is tinted), then style copy fails: must report fault without redirecting.
    auto ev_style_fail = Tap::ModifyEvent::from_regs_(&regs, 0);
    check(!tint_link(ev_style_fail, l, b, colors, scratch, [&](uintptr_t a, void* out, size_t n) {
              if (a == slot(1)) { std::memcpy(out, reinterpret_cast<void*>(a), n); return true; }
              return false;
          }) && reinterpret_cast<uintptr_t>(ev_style_fail.style) == style,
          "a failed style read after matching destination is reported without redirecting");
    // Null page / destination / style are ignored without reading or faulting.
    for (auto [rp, rs, rd] : std::vector<std::tuple<uintptr_t, uintptr_t, uintptr_t>>{
             {0, slot(1), style}, {p, 0, style}, {p, slot(1), 0}}) {
        KilnRegisters nr{};
        nr.rdi = rp, nr.rsi = rs, nr.rdx = rd;
        auto nev = Tap::ModifyEvent::from_regs_(&nr, 0);
        check(tint_link(nev, l, b, colors, scratch, [](uintptr_t, void*, size_t) { return false; }) &&
              reinterpret_cast<uintptr_t>(nev.style) == rd, "null pointers are ignored without reading");
    }
    auto broken = l;
    broken.core = broken.size;
    check(!broken.ok(), "out-of-range tint refused");
    auto overlap = l;
    overlap.glow = overlap.core + 4;
    check(!overlap.ok(), "overlapping core and glow tints refused");
    auto swapped = l;
    swapped.core = 64;
    swapped.glow = 24;
    check(swapped.ok(), "non-overlapping core after glow is accepted");

    // LinkTapState lifecycle regressions (early disable before ready, race before mark_hooked, single lower).
    {
        LinkTapState st;
        check(!st.ready() && !st.is_on(), "ready before installation leaves the tap off");
        st.mark_hooked();
        check(!st.is_on() && st.ready() && st.is_on() && !st.ready(), "tap enables once at ready()");
        st.mark_hooked();
        check(st.is_on() && !st.ready(), "repeated installation cannot reset an active tap");
        check(st.disable() && !st.is_on() && !st.disable(), "tap disables and lowers exactly once");
        st.mark_hooked();
        check(!st.ready() && !st.is_on(), "late installation and ready cannot revive a retired tap");
    }
    {
        LinkTapState st;
        st.mark_hooked();
        check(st.disable() && !st.is_on(), "early on_disabled before ready() lowers immediately");
        check(!st.ready() && !st.is_on() && !st.disable(), "ready() after early disable stays off without double-lowering");
    }
    {
        LinkTapState st;
        check(st.disable(), "on_disabled firing before mark_hooked() lowers immediately");
        st.mark_hooked();
        check(!st.ready() && !st.is_on(), "mark_hooked() after disable does not re-arm the tap");
    }
    {
        LinkTapState st;
        check(!st.retire_hooked() && !st.is_on(), "retire_hooked before installation leaves Initial untouched");
        st.mark_hooked();
        check(st.retire_hooked() && !st.retire_hooked() && !st.is_on(), "retire_hooked disables a hooked tap once");
        check(!st.ready() && !st.disable() && !st.is_on(), "retired tap never enables or double-lowers on later disable");
    }
    {
        LinkTapState st;
        st.mark_hooked();
        check(st.disable() && !st.retire_hooked() && !st.is_on(), "early disable prevents retire_hooked from double-lowering");
    }
}

void definitions() {
    std::printf("== label definitions\n");
    std::string why;
    LabelDef d = label("{\"label\": \"0x8fb8af89\", \"position\": [4000, 1200]}", "mod.a", 1, &why);
    check(why.empty() && d.game && d.target_tag == 0x8fb8af89 && d.has_pos, "a game label by its tag id, moved");
    d = label("{\"label\": \"05989a1e-f028-40b4-87c5-475577b34332\", \"hidden\": true}", "mod.a", 2, &why);
    check(why.empty() && d.game && d.target_tag == 0x8fb8af89 && d.hidden == 1, "a game label by its GUID (the .NET text form), hidden");
    d = label("{\"text\": \"Necromancer\", \"position\": {\"x\": 6000, \"y\": 6000}, \"class\": \"Mage\"}", "mod.a", 3, &why);
    check(why.empty() && !d.game && d.name == "Necromancer" && d.cls == 1, "a new label: text, position, class (its name defaults to its text)");
    d = label("{\"text\": {\"*\": \"Bard\", \"de\": \"Barde\"}, \"name\": \"bard\", \"direction\": 90, \"distance\": 1200}", "mod.a", 4, &why);
    check(why.empty() && d.name == "bard" && d.has_dir && d.direction == 90 && d.has_dist, "a new label in several languages, by direction");
    // review (kiln#283): a direction is kept in 0..359 like the game's own rows (the page corrects an angle by one turn only)
    d = label("{\"label\": \"0x8fb8af89\", \"direction\": 400}", "mod.a", 4, &why);
    const int32_t over = d.direction;
    d = label("{\"label\": \"0x8fb8af89\", \"direction\": -30}", "mod.a", 4, &why);
    const int32_t under = d.direction;
    d = label("{\"label\": \"0x8fb8af89\", \"direction\": -1080.4}", "mod.a", 4, &why);
    check(over == 40 && under == 330 && d.direction == 0, "a direction past a whole turn or below 0 is kept in 0..359 (400 -> 40, -30 -> 330)");
    label("{\"text\": \"X\"}", "mod.a", 5, &why);
    check(!why.empty(), "a new label without a place is refused (" + why + ")");
    label("{\"position\": [1, 2]}", "mod.a", 6, &why);
    check(!why.empty(), "a new label without text is refused");
    label("{\"text\": \"X\", \"position\": [1, 2], \"direction\": 3}", "mod.a", 7, &why);
    check(!why.empty(), "position and direction together are refused");
    label("{\"label\": \"0x8fb8af89\", \"colour\": \"#fff\"}", "mod.a", 8, &why);
    check(why.find("colour") != std::string::npos, "an unknown field is refused, named (" + why + ")");
    label("{\"label\": \"Ranger\"}", "mod.a", 9, &why);
    check(!why.empty(), "a game label is named by its tag id or GUID, not its text (any language)");
    label("{\"text\": \"X\", \"position\": [1, 2], \"class\": \"Bard\"}", "mod.a", 10, &why);
    check(!why.empty(), "an unknown class is refused");
    label("{\"label\": \"0x8fb8af89\", \"name\": \"x\"}", "mod.a", 11, &why);
    check(!why.empty(), "a game label takes no name");
    uint8_t g1[16], g2[16], g3[16];
    label_guid("mod.a", "bard", g1), label_guid("mod.a", "bard", g2), label_guid("mod.b", "bard", g3);
    check(std::memcmp(g1, g2, 16) == 0 && std::memcmp(g1, g3, 16) != 0, "a label's GUID: the same for one mod and name, another for another mod");
    bool clash = false;
    for (const GameRow& r : kGame) clash |= fnv1a32(g1, 16) == r.tag;
    check(!clash && (g1[7] & 0xf0) == 0x40, "its tag is none of the game's");
}

void geometry() {
    std::printf("== geometry\n");
    for (const GameRow& r : kGame) {
        float x = 0, y = 0, dist = 0;
        int32_t dir = 0;
        point_of(kGeo, r.dir, r.dist, &x, &y);
        polar_of(kGeo, x, y, &dir, &dist);
        if (dir != r.dir || !near(dist, r.dist, 0.05f)) check(false, std::string(r.name) + ": point -> polar round trip");
    }
    check(true, "every game label's canvas point turns back into its direction and distance");
    float x = 0, y = 0;
    point_of(kGeo, 0, 163, &x, &y);
    check(near(x, 5000, 0.01f) && near(y, 4000, 0.01f), "direction 0 at distance 163 is 1000 right of the centre (ring 837)");
    int32_t dir = 0;
    float dist = 0;
    polar_of(kGeo, 4000, 1000, &dir, &dist);
    check(dir == 270 && near(dist, 3000 - 837, 0.01f), "a point straight above the centre is direction 270");
    polar_of(kGeo, 4000 + 2000 * static_cast<float>(std::cos(10.4 * kPi / 180)), 4000 + 2000 * static_cast<float>(std::sin(10.4 * kPi / 180)), &dir, &dist);
    check(dir == 10, "a direction rounds to whole degrees (10.4 -> 10)");
}

void rows() {
    std::printf("== rows\n");
    const HintLayout L = layout();
    check(L.ok(), "the measured layout checks out");
    HintLayout bad = L;
    bad.distance = 34;
    check(!bad.ok(), "a field past the row is refused");
    const std::vector<Hint> g = game_hints();
    std::vector<uint8_t> row(36, 0xcc);
    write_hint(row.data(), L, g[2]);
    const Hint back = read_hint(row.data(), L);
    check(std::memcmp(back.label, g[2].label, 16) == 0 && back.direction == 285 && back.distance == 1850 && back.color == g[2].color &&
              back.primary,
          "a row writes and reads back");
    check(row[0x11] == 0xcc, "the bytes Kiln does not know stay (padding after isPrimary)");
    for (size_t i = 0; i < g.size(); ++i)
        if (g[i].tag() != kGame[i].tag) check(false, std::string(kGame[i].name) + "'s tag id");
    check(true, "every game label's tag id is FNV-1a-32 of its GUID (as skills/HintTagId)");
}

void build() {
    std::printf("== the page's labels\n");
    const std::vector<Hint> g = game_hints();
    const ClassColors cc = class_colors(g, kKeys);
    check(cc.c[0].value == 0xff4c4cc9 && cc.c[1].value == 0xffd58840 && cc.c[2].value == 0xff2cb667,
          "a class's colour is its game labels' (Warrior's is not its key colour)");
    check(cc.c[1].intensity == 1.0f && cc.c[0].intensity == 0.7f, "... at the brightest of them");
    check(cc.c[3].value == 0xff00b1ff && cc.c[3].intensity == 1.0f, "Neutral has no game label: its key colour");

    const Outcome none = build_labels(g, {}, kGeo, kKeys);
    check(!none.changed && none.drawn.size() == 12, "with no definitions the page draws the game's twelve, unchanged");
    std::vector<LabelDef> defs;
    if (!vanilla) {
        defs.push_back(label("{\"label\": \"0x8fb8af89\", \"position\": [4000, 1200]}", "mod.b", 1));               // Ranger moved
        defs.push_back(label("{\"label\": \"0xbff96bd6\", \"hidden\": true}", "mod.b", 2));                         // Athlete hidden
        defs.push_back(label("{\"label\": \"0x65c29ce6\", \"class\": \"Warrior\", \"intensity\": 0.5}", "mod.b", 3));  // Wizard red
        defs.push_back(label("{\"label\": \"0x423de6b6\", \"text\": \"Cleric\"}", "mod.b", 4));                     // Healer retexted
        defs.push_back(label("{\"text\": \"Necromancer\", \"position\": [6000, 6000], \"class\": \"Mage\"}", "mod.b", 5));
        defs.push_back(label("{\"text\": \"Bard\", \"direction\": 0, \"distance\": 100, \"color\": \"#ff00ff\", \"primary\": false}", "mod.b", 6));
        defs.push_back(label("{\"label\": \"0xdeadbeef\", \"hidden\": true}", "mod.b", 7));                         // no such label
        defs.push_back(label("{\"label\": \"0x8fb8af89\", \"direction\": 280}", "mod.c", 8));  // mod.c after mod.b: its direction wins
        defs.push_back(label("{\"text\": \"Bard\", \"direction\": 5, \"distance\": 100}", "mod.b", 9));  // the same name again: replaces
    }
    std::vector<const LabelDef*> ptrs;
    for (const LabelDef& d : defs) ptrs.push_back(&d);
    const Outcome o = build_labels(g, ptrs, kGeo, kKeys);
    check(o.changed, "the page's labels differ from the game's");
    check(o.drawn.size() == 13, "11 game labels (one hidden) and 2 of the mod's (" + std::to_string(o.drawn.size()) + ")");
    const Drawn* ranger = find_tag(o, 0x8fb8af89);
    check(ranger && ranger->changed && ranger->hint.direction == 280 && near(ranger->hint.distance, 2800 - 837, 0.5f) &&
              ranger->owner_id == "mod.c",
          "Ranger: moved up by mod.b, its direction then mod.c's");
    check(!find_tag(o, 0xbff96bd6), "Athlete is left out");
    const Drawn* wizard = find_tag(o, 0x65c29ce6);
    check(wizard && wizard->hint.color.value == 0xff4c4cc9 && wizard->hint.color.intensity == 0.5f && wizard->hint.direction == 15,
          "Wizard in the Warrior labels' colour, intensity 0.5, in its place");
    const Drawn* healer = find_tag(o, 0x423de6b6);
    uint8_t cleric[16];
    label_guid("mod.b", hex32(0x423de6b6u), cleric);
    check(healer && std::memcmp(healer->hint.label, cleric, 16) == 0 && healer->hint.tag() != 0x423de6b6,
          "Healer draws its own text's GUID (the text goes to the loca under its tag)");
    const Drawn* survivor = find_tag(o, 0x1b1c2cd3);
    check(survivor && !survivor->changed && survivor->hint.direction == 225, "an untouched game label stays the game's");
    check(o.drawn[0].game_tag == 0x1b1c2cd3 && o.drawn[10].game_tag == 0x5f836483, "the game's labels keep the game's order");
    if (o.drawn.size() < 13) {
        check(false, "the mod's two labels are drawn after the game's");
        return;
    }
    const Drawn& necro = o.drawn[11];
    float x = 0, y = 0;
    point_of(kGeo, necro.hint.direction, necro.hint.distance, &x, &y);
    check(!necro.game && necro.hint.color.value == 0xffd58840 && necro.hint.primary && near(x, 6000, 25) && near(y, 6000, 25),
          "Necromancer: a new label in the Mage labels' colour, primary, within half a degree of its point");
    const Drawn& bard = o.drawn[12];
    check(!bard.game && bard.hint.direction == 5 && bard.hint.color.value == 0xff00b1ff && bard.hint.primary,
          "Bard: the same name again replaced the first wholly (direction 5, Neutral's colour, primary)");
    check(o.problems.size() == 1 && o.problems[0].find("0xdeadbeef") != std::string::npos, "a label naming no game label is reported");
}

void tree_fields() {
    std::printf("== \"color\" on node definitions and edits (tree.cpp)\n");
    std::string why;
    EditDef e;
    check(parse_edit(J("{\"node\": \"0x5c030681\", \"color\": \"#ff8000\"}"), &e, &why) && e.color == json("#ff8000"),
          "an edit takes \"color\"");
    EditDef bad;
    EditDef incoming;
    check(parse_edit(J(R"({"node":"0x5c030681","linkColor":"#389afc80"})"), &incoming, &why),
          "a game edit accepts a tint for incoming links");
    check(incoming.link_color == "#389afc80" && incoming.color.is_null(), "link and node colours remain separate");
    check(!parse_edit(J(R"({"node":"0x5c030681","linkColor":false})"), &bad, &why) && why.find("linkColor") != std::string::npos,
          "an invalid incoming tint is refused by name");
    check(!parse_edit(J("{\"node\": \"0x5c030681\", \"color\": \"orange\"}"), &bad, &why), "an edit's bad colour is refused (" + why + ")");
    NodeDef n;
    check(parse_node(J("{\"guid\": \"1c2d3e4f-0000-4000-8000-000000000001\", \"name\": \"Entry\", \"entry\": true, \"position\": [1, 2], "
                       "\"color\": {\"idle\": \"#203040\", \"activated\": \"#406080\"}}"),
                     &n, &why) &&
              n.color.is_object(),
          "a node definition takes \"color\"");
    NodeDef bad_node;
    NodeDef linked;
    check(parse_node(J(R"({"guid":"1c2d3e4f-0000-4000-8000-000000000003","name":"N","from":"0x20","linkColor":"#ff9900"})"),
                     &linked, &why) && linked.link_color == "#ff9900", "a new node can tint its incoming links");
    check(!parse_node(J(R"({"guid":"1c2d3e4f-0000-4000-8000-000000000002","name":"N","from":"0x20","linkColor":"purple"})"),
                      &bad_node, &why) && why.find("linkColor") != std::string::npos,
          "an invalid node link tint is refused by name");
    check(!parse_node(J("{\"guid\": \"1c2d3e4f-0000-4000-8000-000000000002\", \"name\": \"N\", \"from\": \"0x5c030681\", \"color\": 7}"),
                      &bad_node, &why),
          "a node's bad colour is refused");
}

// Simulated address space for host testing of skills.labels boot arenas and fallback behaviour (kiln#328).
class SimSpace final : public kc::nearmem::Space {
public:
    kc::nearmem::Limits lim;
    bool wine_pages = false;
    std::map<uintptr_t, uintptr_t> used;
    std::map<uintptr_t, uintptr_t> ours;
    uint64_t clock = 0, queries = 0, reserves = 0, commits = 0, committed_bytes = 0;
    uintptr_t front_hint = 0;
    bool fail_commit = false;

    uintptr_t round(uintptr_t n) const { return (n + lim.granularity - 1) & ~(lim.granularity - 1); }

    kc::nearmem::Limits limits() override { return lim; }

    bool query(uintptr_t addr, kc::nearmem::Region* out) override {
        const bool ok = query_true(addr, out);
        if (ok && wine_pages && addr >= lim.lowest) {
            const uintptr_t page = addr & ~uintptr_t(0xFFF);
            const uintptr_t end = out->base + out->size;
            out->base = page;
            out->size = end - page;
        }
        return ok;
    }

    bool query_true(uintptr_t addr, kc::nearmem::Region* out) {
        ++queries;
        ++clock;
        if (addr > lim.highest) return false;
        if (addr < lim.lowest) {
            *out = kc::nearmem::Region{0, lim.lowest, false, 0};
            return true;
        }
        auto next = used.upper_bound(addr);
        uintptr_t gap_start = lim.lowest;
        if (next != used.begin()) {
            auto prev = std::prev(next);
            if (addr < prev->first + prev->second) {
                *out = kc::nearmem::Region{prev->first, prev->second, false, prev->first};
                return true;
            }
            gap_start = prev->first + prev->second;
        }
        const uintptr_t gap_end = next == used.end() ? lim.highest + 1 : next->first;
        *out = kc::nearmem::Region{gap_start, gap_end - gap_start, true, 0};
        return true;
    }

    bool is_free(uintptr_t at, uintptr_t n) const {
        if (at < lim.lowest || at + n > lim.highest + 1 || at + n < at) return false;
        auto next = used.lower_bound(at);
        if (next != used.end() && next->first < at + n) return false;
        if (next != used.begin()) {
            auto prev = std::prev(next);
            if (prev->first + prev->second > at) return false;
        }
        return true;
    }

    uintptr_t reserve(uintptr_t at, uintptr_t n) override {
        ++reserves;
        n = round(n);
        if (at % lim.granularity || !is_free(at, n)) return 0;
        used[at] = n;
        ours[at] = n;
        return at;
    }

    LabelMemory::Release releaser() {
        return [this](uintptr_t at) {
            if (ours.erase(at) != 1 || used.erase(at) != 1) check(false, "released an unowned reservation");
        };
    }

    bool commit(uintptr_t at, uintptr_t n) override {
        ++commits;
        if (fail_commit) return false;
        auto it = ours.upper_bound(at);
        if (it == ours.begin()) return false;
        --it;
        if (at < it->first || at + n > it->first + it->second) return false;
        committed_bytes += n;
        return true;
    }

    uintptr_t front(uintptr_t n) override {
        n = round(n);
        uintptr_t a = std::max(lim.lowest, round(front_hint));
        for (;;) {
            if (a + n > lim.highest + 1) return 0;
            if (is_free(a, n)) return a;
            auto it = used.upper_bound(a);
            if (it == used.begin()) return 0;
            --it;
            a = round(it->first + it->second);
        }
    }

    uint64_t now_us() override { return clock; }

    void take(uintptr_t at, uintptr_t n) {
        n = round(n);
        used[at] = n;
    }

    void fill(uintptr_t lo, uintptr_t hi, uintptr_t piece) {
        uintptr_t a = lo;
        while (a < hi) {
            kc::nearmem::Region r;
            if (!query_true(a, &r)) break;
            const uintptr_t e = std::min(r.base + r.size, hi);
            if (r.free)
                for (uintptr_t b = std::max(a, r.base); b < e; b += piece) used[b] = std::min(piece, e - b);
            a = e;
        }
        queries = 0;
        clock = 0;
    }
};

struct NearLogs {
    std::vector<std::pair<int, std::string>> lines;
    kc::nearmem::NearMemory::Log sink() {
        return [this](int level, const std::string& text) { lines.emplace_back(level, text); };
    }
    int warnings() const {
        int n = 0;
        for (const auto& l : lines) n += l.first != 0;
        return n;
    }
    bool has(const std::string& needle, int level = -1) const {
        for (const auto& l : lines)
            if ((level < 0 || l.first == level) && l.second.find(needle) != std::string::npos) return true;
        return false;
    }
};

bool in_own_arena(const kc::nearmem::NearMemory& nm, uintptr_t buf, size_t n) {
    for (const auto& a : nm.arenas())
        if (buf >= a.base && buf + n <= a.base + a.size) return true;
    return false;
}

void near_arena() {
    std::printf("== skills.labels near-memory boot arena and warnings (kiln#328)\n");
    constexpr uintptr_t KB = 0x400, MB = 0x100000, GB = 0x40000000;
    constexpr uintptr_t kFront = 0x0000026C00000000ull;   // Windows 11 high-entropy VA front
    constexpr uintptr_t kHeader = 0x0000026D61536320ull;  // kiln#328 UI bundle classHints header
    constexpr size_t kRowSize = 36;

    // Signed 32-bit self-relative offset bounds.
    {
        int32_t rel = 0;
        check(!label_offset_in_reach(kHeader, 0, &rel), "null buffer is out of reach");
        check(label_offset_in_reach(kHeader, kHeader + static_cast<uintptr_t>(INT32_MAX), &rel) && rel == INT32_MAX,
              "+INT32_MAX lies in reach");
        check(!label_offset_in_reach(kHeader, kHeader + static_cast<uintptr_t>(INT32_MAX) + 1u, &rel),
              "+INT32_MAX + 1 is out of reach");
        const uintptr_t max_neg = static_cast<uintptr_t>(INT32_MAX) + 1u;
        check(label_offset_in_reach(kHeader, kHeader - max_neg, &rel) && rel == INT32_MIN,
              "INT32_MIN lies in reach");
        check(!label_offset_in_reach(kHeader, kHeader - max_neg - 1u, &rel),
              "INT32_MIN - 1 is out of reach");
    }

    for (const bool wine : {false, true}) {
        const std::string mode = wine ? "Wine" : "Windows";

        // 1. Reproduce kiln#328 without boot(): kiln.content takes 319 chunks, game fills window around kHeader.
        {
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = kFront;
            NearLogs clg, slg;
            kc::nearmem::NearMemory content(sp, kc::nearmem::Config{}, clg.sink());
            content.boot();
            LabelMemory skills(sp, slg.sink(), sp.releaser());  // deliberately unbooted
            for (int i = 0; i < 319; ++i) {
                const uintptr_t target = kFront + 0x10000000ull + static_cast<uintptr_t>(i) * 0x400000ull;
                content.alloc(target, 256 * KB - 16);
            }
            sp.fill(kFront - 4 * GB, kFront + 24 * GB, 4 * MB);
            const uintptr_t b = skills.alloc_rows(kHeader, 13, kRowSize);
            check(b == 0 && slg.warnings() == 1 && slg.has("no arena was set aside at boot", 1),
                  mode + ": unbooted skills.labels reproduces kiln#328 failure when window is full");
        }

        // 2. Fix: boot() works in both load orders (content->skills, skills->content) and standalone,
        //    commits 0 bytes at boot, survives 319 content chunks + full 4 GB window, and commits 64 KiB on use.
        for (int order = 0; order < 3; ++order) {
            const std::string tag = mode + (order == 0 ? " (content->skills)" : order == 1 ? " (skills->content)" : " (skills only)");
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = kFront;
            NearLogs clg, slg;
            kc::nearmem::NearMemory content(sp, kc::nearmem::Config{}, clg.sink());
            LabelMemory skills(sp, slg.sink(), sp.releaser());

            if (order == 0) {
                content.boot();
                check(skills.boot() && !skills.boot() && skills.booted(), tag + ": skills boot() is idempotent");
            } else if (order == 1) {
                check(skills.boot() && !skills.boot() && skills.booted(), tag + ": skills boot() is idempotent");
                content.boot();
            } else {
                check(skills.boot() && skills.booted(), tag + ": skills boot() succeeds standalone");
            }

            check(sp.commits == 0 && sp.committed_bytes == 0,
                  tag + ": boot reserves VA only (0 bytes committed when no mod defines labels)");
            check(slg.has("1 MB set aside at 000000006FF00000", 0) &&
                      slg.has("7 arena(s) of 1 MB set aside above 4 GB", 0) && !slg.has(" 0 MB", 0),
                  tag + ": boot logs accurate 1 MB arena sizes");
            if (order != 2) {
                check(!content.arenas().empty() && content.arenas().front().base == 0x78000000,
                      tag + ": kiln.content keeps its preferred 0x78000000 low arena");
                int content_ok = 0;
                for (int i = 0; i < 319; ++i) {
                    const uintptr_t target = kFront + 0x10000000ull + static_cast<uintptr_t>(i) * 0x400000ull;
                    if (content.alloc(target, 256 * KB - 16)) ++content_ok;
                }
                check(content_ok == 319 && clg.warnings() == 0,
                      tag + ": kiln.content allocates all 319 chunks without warnings");
            }

            // Fill every remaining free byte across the entire 28 GB span before the SKILLS page opens.
            sp.fill(kFront - 4 * GB, kFront + 24 * GB, 4 * MB);
            const uint64_t q_before = sp.queries;
            const uint64_t bytes_before = sp.committed_bytes;

            size_t cap = 0;
            int32_t rel = 0;
            const uintptr_t b = skills.alloc_rows(kHeader, 13, kRowSize, &cap, &rel);
            check(b != 0 && cap == 64 && b % 16 == 0, tag + ": 13 labels allocate 64-row (2304 B) buffer");
            check(static_cast<uintptr_t>(static_cast<intptr_t>(kHeader) + rel) == b,
                  tag + ": signed 32-bit self-relative offset reaches buffer from UI bundle header");
            check(in_own_arena(skills.raw(), b, cap * kRowSize),
                  tag + ": buffer comes from skills' own boot arena");
            check(sp.queries == q_before && slg.warnings() == 0,
                  tag + ": served from boot arena with zero runtime scans and zero warnings");
            check(sp.committed_bytes - bytes_before == 64 * KB,
                  tag + ": commits only one 64 KiB chunk on first label draw");

            // Growing from 64 -> 100 rows reuses the same 64 KiB chunk with 0 extra commits (any courtesy scan for a
            // chunk 1..2 GB away stays strictly bounded by optional_budget).
            const uint64_t commits_after_first = sp.commits;
            const uint64_t q_before_grow = sp.queries;
            size_t cap2 = 0;
            const uintptr_t b2 = skills.alloc_rows(kHeader, 100, kRowSize, &cap2);
            check(b2 != 0 && cap2 == 100 && sp.commits == commits_after_first &&
                      sp.queries - q_before_grow <= 2ull * label_near_config().optional_budget + 4,
                  tag + ": growing to 100 rows reuses the 64 KiB chunk with no extra commit");

            // Growing to kMaxHints (4096 rows = 147,456 B) commits a fresh chunk from the 1 MiB boot arena with 0 scans.
            const uint64_t q_before_max = sp.queries;
            size_t cap3 = 0;
            const uintptr_t b3 = skills.alloc_rows(kHeader, 4096, kRowSize, &cap3);
            check(b3 != 0 && cap3 == 4096 && in_own_arena(skills.raw(), b3, cap3 * kRowSize) &&
                      sp.queries == q_before_max,
                  tag + ": 4096 rows fit in the boot arena without scanning");

            // Reloading a second UI bundle 11 GiB higher (out of reach of rung 2's chunks) hits rung 3 with 0 scans.
            const uint64_t q_before_reload = sp.queries;
            const uintptr_t kHeader2 = kFront + 11 * GB + 0xF080ull;
            int32_t rel2 = 0;
            const uintptr_t b4 = skills.alloc_rows(kHeader2, 13, kRowSize, &cap, &rel2);
            check(b4 != 0 && static_cast<uintptr_t>(static_cast<intptr_t>(kHeader2) + rel2) == b4 &&
                      sp.queries == q_before_reload && slg.warnings() == 0,
                  tag + ": reloaded UI bundle in another rung allocates without scanning");
        }

        // 3. Shifted content rung + pre-start gap below first_high (#292 + #328 combined).
        {
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = kFront;
            const kc::nearmem::Config def;
            // Block rung 1 so content shifts +128 MiB onto skills' nominal rung 1; skills bridges via boot spare.
            sp.take(kFront + def.ladder_stride, 64 * MB);
            NearLogs clg, slg;
            kc::nearmem::NearMemory content(sp, def, clg.sink());
            LabelMemory skills(sp, slg.sink(), sp.releaser());
            content.boot();
            skills.boot();
            sp.fill(kFront - 4 * GB, kFront + 24 * GB, 4 * MB);
            const uint64_t q_before = sp.queries;
            const uintptr_t near_shifted = kFront + def.ladder_stride + 128 * MB + 0xF080ull;
            const uintptr_t below_start = kFront - 2800 * MB + 0xF080ull;
            int32_t rel1 = 0, rel2 = 0;
            const uintptr_t p1 = skills.alloc_rows(near_shifted, 13, kRowSize, nullptr, &rel1);
            const uintptr_t p2 = skills.alloc_rows(below_start, 13, kRowSize, nullptr, &rel2);
            check(p1 != 0 && p2 != 0 && sp.queries == q_before && slg.warnings() == 0,
                  mode + ": shifted rung and pre-start gap both serve from boot spares without scanning");
        }

        // 4. Wine low-4 GB layout: no collision with kiln.content, 490 MiB mapping stays contiguous, fallback works.
        {
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = 0x10030000;
            NearLogs clg, slg;
            kc::nearmem::NearMemory content(sp, kc::nearmem::Config{}, clg.sink());
            LabelMemory skills(sp, slg.sink(), sp.releaser());
            content.boot();
            skills.boot();
            check(sp.is_free(0x50030000, 490 * MB),
                  mode + ": Wine 490 MiB low mapping remains contiguous below 0x6FF00000");
            sp.fill(0x10000, 0x100000000ull, 4 * MB);
            const uint64_t q_before = sp.queries;
            int32_t rel = 0;
            const uintptr_t low_hdr = 0x0D7A83F0ull;
            const uintptr_t p = skills.alloc_rows(low_hdr, 13, kRowSize, nullptr, &rel);
            check(p != 0 && static_cast<uintptr_t>(static_cast<intptr_t>(low_hdr) + rel) == p &&
                      sp.queries == q_before && slg.warnings() == 0,
                  mode + ": low-4 GB UI bundle served from 0x6FF00000 boot arena without scanning");

            // Fallback when 0x6FF00000 is taken.
            SimSpace sp2;
            sp2.wine_pages = wine;
            sp2.take(0x6FF00000, 64 * KB);
            NearLogs slg2;
            LabelMemory skills2(sp2, slg2.sink(), sp2.releaser());
            skills2.boot();
            check(!skills2.raw().arenas().empty() && skills2.raw().arenas().front().base == 0x6FE00000,
                  mode + ": taken 0x6FF00000 falls back to 0x6FE00000");

            // If content's first choice is occupied it needs all 128 MiB ending at 0x78000000.
            SimSpace sp3;
            sp3.wine_pages = wine;
            sp3.front_hint = 0x10030000;
            sp3.take(0x78000000, 64 * KB);
            LabelMemory first(sp3, slg.sink(), sp3.releaser());
            first.boot();
            kc::nearmem::NearMemory second(sp3, kc::nearmem::Config{}, clg.sink());
            second.boot();
            check(!second.arenas().empty() && second.arenas().front().base == 0x70000000 &&
                      sp3.is_free(0x50030000, 490 * MB),
                  mode + ": skills first leaves content's second low candidate and Wine mapping intact");
        }

        // 5. Clean reset / re-init, invalid inputs, and exhaustion fallback.
        {
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = kFront;
            NearLogs slg;
            LabelMemory skills(sp, slg.sink(), sp.releaser());
            check(skills.boot() && skills.booted() && !skills.raw().arenas().empty(),
                  mode + ": initial boot reserves arenas");
            const auto original = sp.ours;
            skills.reset();
            check(!skills.booted() && skills.raw().arenas().empty() && skills.raw().chunks().empty() &&
                      sp.ours.empty() && sp.used.empty(),
                  mode + ": reset releases all boot reservations, including spares");
            check(skills.boot() && skills.booted() && sp.ours == original,
                  mode + ": re-init after reset can reserve the same addresses");

            check(skills.alloc_rows(0, 13, kRowSize) == 0 && skills.alloc_rows(kHeader, 13, 0) == 0 &&
                      skills.alloc_rows(kHeader, SIZE_MAX, kRowSize) == 0,
                  mode + ": invalid header/row arguments fail cleanly without allocating");

            // Exhaustion: target far beyond the boot ladder with its entire 4 GB window filled.
            const uintptr_t kFar = 0x0000030000000000ull;
            sp.fill(kFar - 2 * GB, kFar + 2 * GB, 4 * MB);
            const uintptr_t fail_far = skills.alloc_rows(kFar, 13, kRowSize);
            check(fail_far == 0 && slg.warnings() == 1 && !slg.has("no arena was set aside at boot", 1) &&
                      slg.has("out of reach", 1),
                  mode + ": exhausted window reports boot arenas as out of reach instead of unbooted");

            // Commit refusal inside an in-reach boot arena.
            sp.fail_commit = true;
            const uintptr_t fail_commit = skills.alloc_rows(kHeader, 13, kRowSize);
            check(fail_commit == 0 && slg.has("refused to commit", 1),
                  mode + ": commit failure returns 0 cleanly and logs refusal");
            sp.fail_commit = false;
            const uintptr_t other = kFar + 8 * GB;
            check(skills.alloc_rows(other, 13, kRowSize) && sp.ours.size() > original.size(),
                  mode + ": out-of-ladder target uses a runtime reservation");
            skills.reset();
            check(sp.ours.empty() && !sp.is_free(kFar, MB),
                  mode + ": reset releases runtime arenas too, leaving unrelated reservations alone");
        }
        {
            SimSpace sp;
            sp.wine_pages = wine;
            sp.front_hint = kFront;
            NearLogs slg;
            LabelMemory skills(sp, slg.sink(), sp.releaser());
            skills.boot();
            check(!skills.alloc_rows(kHeader, SIZE_MAX, 1) && !sp.commits,
                  mode + ": 16-byte alignment overflow is refused before allocating");
        }
    }

    // 6. Updated fallback warning messages: clear, honest, and never claiming restarting fixes it.
    {
        const std::string m_labels = disabled_message("skills.labels", kNoNearMemoryReason);
        const std::string m_colors = disabled_message("skills.node_colors", "a node's glow colours could not be written");
        const std::string m_links = disabled_message("skills.link_colors", "a link's destination or style could not be read");
        const std::string m_desc =
            disabled_message("skills.tooltip_values", "the skill level could not be read", "level-scaled descriptions stay at level one");
        for (const std::string& m : {m_labels, m_colors, m_links, m_desc}) {
            check(m.find("until the game restarts") == std::string::npos && m.find("restart") == std::string::npos,
                  "disabled warning does not tell the user to restart: " + m);
            check(m.find("(feature disabled)") != std::string::npos,
                  "disabled warning states the feature is disabled: " + m);
        }
        check(m_labels.find("skills.labels") != std::string::npos &&
                  m_labels.find("within 2 GB of the UI bundle") != std::string::npos &&
                  m_labels.find("the SKILLS page draws the game's own") != std::string::npos,
              "skills.labels near-memory warning is clear and specific: " + m_labels);
        check(m_desc.find("level-scaled descriptions stay at level one") != std::string::npos,
              "skills.tooltip_values warning keeps its level-one fallback detail");
    }
}
}  // namespace

int main(int argc, char** argv) {
    vanilla = argc > 1 && std::string(argv[1]) == "--vanilla";
    colors();
    sections();
    link_draw();
    definitions();
    geometry();
    rows();
    build();
    tree_fields();
    near_arena();
    if (failures) {
        std::printf("FAIL test_look: %d check(s) failed%s\n", failures, vanilla ? " (--vanilla: the game alone)" : "");
        return 1;
    }
    std::printf("PASS test_look\n");
    return 0;
}
