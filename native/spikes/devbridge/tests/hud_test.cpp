// SPDX-License-Identifier: MIT
// hud_parts and hud_edit against a fake kiln.ui.gamehud table (no game): the edit list's reading, the answers' JSON, an older
// core's table, and the commands through the service.
#include <doctest.h>

#include <string>
#include <vector>

#include "hud.h"
#include "json.h"
#include "protocol.h"
#include "service.h"

using namespace kiln::devbridge;

namespace {

struct Fake {
    uint32_t asked = 0;
    uint32_t ready = KILN_UI_GAMEHUD_PARTS | KILN_UI_GAMEHUD_PART_SCALE;
    KilnResult prepare_result = KILN_OK;
    KilnResult edit_result = KILN_OK;
    std::vector<KilnUiGameHudPartEdit> kept;
    int edit_calls = 0;
};
Fake g;

KilnResult KILN_CALL f_prepare(uint32_t kinds, KilnUiGameHudState* out) {
    g.asked = kinds;
    out->ready = g.ready;
    return g.prepare_result;
}
KilnResult KILN_CALL f_parts(KilnUiGameHudPart* out, uint32_t cap, uint32_t* count, float* w, float* h) {
    static const char* names[15] = {"vitals", "buffs", "hotbar", "compass", "shroud", "quests", "oxygen",
                                    "loot", "boss", "crosshair", "chat", "notifications", "multitool", "stamina_ring", "mapEdge"};
    for (uint32_t i = 0; i < cap && i < 15; ++i) {
        out[i] = KilnUiGameHudPart{};
        out[i].size = sizeof(KilnUiGameHudPart);
        out[i].id = i;
        out[i].flags = i == 0 ? (KILN_UI_GAMEHUD_PART_SEEN | KILN_UI_GAMEHUD_PART_DRAWN | KILN_UI_GAMEHUD_PART_EDITED) : 0;
        if (i < KILN_UI_GAMEHUD_PART_COUNT) {
            out[i].x = 20.5f;
            out[i].y = 30;
            out[i].w = 341;
            out[i].h = 188;
        }
        out[i].name = KilnStr{names[i], std::char_traits<char>::length(names[i])};
    }
    *count = cap < 15 ? cap : 15;
    *w = 2084.2f;
    *h = 1080;
    return KILN_OK;
}
KilnResult KILN_CALL f_edit(const KilnUiGameHudPartEdit* e, uint32_t n) {
    ++g.edit_calls;
    if (g.edit_result == KILN_OK) g.kept.assign(e, e + n);
    return g.edit_result;
}
KilnUiGameHudApi table() {
    g = Fake{};
    KilnUiGameHudApi t{};
    t.header = {sizeof(KilnUiGameHudApi), KILN_UI_GAMEHUD_VERSION};
    t.prepare = &f_prepare;
    t.set_hints = nullptr;
    t.parts = &f_parts;
    t.set_part_edits = &f_edit;
    return t;
}

json::Value parse(const char* s) {
    auto r = json::parse(s);
    REQUIRE(r.value.has_value());
    return *r.value;
}
json::Value reply_of(const std::string& line) { return parse(line.c_str()); }

}  // namespace

TEST_CASE("hud: part names and numbers") {
    CHECK(std::string(hud_part_name(0)) == "vitals");
    CHECK(std::string(hud_part_name(12)) == "multitool");
    CHECK(std::string(hud_part_name(13)) == "stamina_ring");
    CHECK(std::string(hud_part_name(14)) == "mapEdge");
    CHECK(std::string(hud_part_name(15)) == "");
    CHECK(hud_part_id(parse("\"Hotbar\"")) == 2u);
    CHECK(hud_part_id(parse("\"stamina_ring\"")) == 13u);
    CHECK(hud_part_id(parse("\"7\"")) == 7u);
    CHECK(hud_part_id(parse("13")) == 13u);
    CHECK(hud_part_id(parse("14")) == 14u);
    CHECK(hud_part_id(parse("\"mapEdge\"")) == 14u);
    CHECK(hud_part_id(parse("\"MAPEDGE\"")) == KILN_UI_GAMEHUD_PART_MAP_EDGE);
    CHECK_FALSE(hud_part_id(parse("15")));
    CHECK_FALSE(hud_part_id(parse("-1")));
    CHECK_FALSE(hud_part_id(parse("1.5")));
    CHECK_FALSE(hud_part_id(parse("\"nope\"")));
    CHECK_FALSE(hud_part_id(parse("true")));
    CHECK(hud_result_name(KILN_ERR_UNAVAILABLE) == "UNAVAILABLE");
    CHECK(hud_result_name(99) == "RESULT_99");
}

TEST_CASE("hud: an edit list's reading, defaults for what is missing") {
    std::vector<KilnUiGameHudPartEdit> e;
    std::string err;
    REQUIRE(parse_hud_edits(parse(R"([{"part":"vitals","dx":10,"dy":-5.5,"scale":1.5},{"part":3,"hidden":true,"outline":true},{"part":"chat"}])"), &e, &err));
    REQUIRE(e.size() == 3);
    CHECK(e[0].id == 0);
    CHECK(e[0].dx == 10.0f);
    CHECK(e[0].dy == -5.5f);
    CHECK(e[0].scale == 1.5f);
    CHECK(e[0].flags == 0);
    CHECK(e[1].id == 3);
    CHECK(e[1].scale == 1.0f);
    CHECK(e[1].flags == (KILN_UI_GAMEHUD_PART_HIDDEN | KILN_UI_GAMEHUD_PART_OUTLINE));
    CHECK(e[2].id == 10);
    CHECK(e[2].dx == 0.0f);
    CHECK(e[2].reserved == 0);
    REQUIRE(parse_hud_edits(parse(R"([{"part":"stamina_ring","dy":10},{"part":"mapEdge","hidden":true}])"), &e, &err));
    REQUIRE(e.size() == 2);
    CHECK(e[0].id == KILN_UI_GAMEHUD_PART_STAMINA_RING);
    CHECK(e[1].id == KILN_UI_GAMEHUD_PART_MAP_EDGE);
    CHECK(e[1].flags == KILN_UI_GAMEHUD_PART_HIDDEN);
    REQUIRE(parse_hud_edits(parse("[]"), &e, &err));
    CHECK(e.empty());
}

TEST_CASE("hud: a bad edit list says where") {
    std::vector<KilnUiGameHudPartEdit> e;
    std::string err;
    CHECK_FALSE(parse_hud_edits(parse("{}"), &e, &err));
    CHECK(err.find("array") != std::string::npos);
    CHECK_FALSE(parse_hud_edits(parse("[1]"), &e, &err));
    CHECK(err.find("edits[0]") != std::string::npos);
    CHECK_FALSE(parse_hud_edits(parse(R"([{"part":"vitals"},{"dx":1}])"), &e, &err));
    CHECK(err.find("edits[1]") != std::string::npos);
    CHECK(err.find("part") != std::string::npos);
    CHECK_FALSE(parse_hud_edits(parse(R"([{"part":"vitals","dx":"1"}])"), &e, &err));
    CHECK(err.find("dx") != std::string::npos);
    CHECK_FALSE(parse_hud_edits(parse(R"([{"part":"vitals","hidden":1}])"), &e, &err));
    CHECK(err.find("hidden") != std::string::npos);
    CHECK_FALSE(parse_hud_edits(parse(R"([{"part":"bad"}])"), &e, &err));
}

TEST_CASE("hud_parts: prepare with both kinds, then the parts as JSON") {
    KilnUiGameHudApi t = table();
    const HudAnswer a = hud_parts_answer(&t);
    REQUIRE(a.ok);
    CHECK(g.asked == (KILN_UI_GAMEHUD_PARTS | KILN_UI_GAMEHUD_PART_SCALE));
    const json::Value v = reply_of("{" + a.members + "}");
    CHECK(v.get("ready")->get("bits")->n == 12);
    CHECK(v.get("ready")->get("parts")->b);
    CHECK(v.get("ready")->get("scale")->b);
    CHECK(v.get("space")->get("w")->n == doctest::Approx(2084.2));
    CHECK(v.get("space")->get("h")->n == 1080);
    const json::Value* parts = v.get("parts");
    REQUIRE(parts->arr.size() == 15);
    CHECK(parts->arr[0].get("name")->s == "vitals");
    CHECK(parts->arr[0].get("id")->n == 0);
    CHECK(parts->arr[0].get("seen")->b);
    CHECK(parts->arr[0].get("drawn")->b);
    CHECK(parts->arr[0].get("edited")->b);
    CHECK(parts->arr[0].get("x")->n == 20.5);
    CHECK(parts->arr[0].get("h")->n == 188);
    CHECK_FALSE(parts->arr[1].get("seen")->b);
    CHECK(parts->arr[12].get("name")->s == "multitool");
    CHECK(parts->arr[13].get("name")->s == "stamina_ring");
    CHECK(parts->arr[14].get("name")->s == "mapEdge");
    CHECK(parts->arr[14].get("w")->n == 0);
}

TEST_CASE("hud_parts: not ready, or prepare refused, is unavailable with the reason") {
    KilnUiGameHudApi t = table();
    g.ready = 0;
    HudAnswer a = hud_parts_answer(&t);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
    CHECK(a.error.find("ui.game_hud_parts") != std::string::npos);
    g.ready = KILN_UI_GAMEHUD_PARTS;  // scale off: still fine
    a = hud_parts_answer(&t);
    REQUIRE(a.ok);
    CHECK(reply_of("{" + a.members + "}").get("ready")->get("scale")->b == false);
    g.prepare_result = KILN_ERR_UNAVAILABLE;
    a = hud_parts_answer(&t);
    CHECK_FALSE(a.ok);
    CHECK(a.error.find("UNAVAILABLE") != std::string::npos);
}

TEST_CASE("hud: no table, or an older core's table, answers a clear error and calls nothing") {
    HudAnswer a = hud_parts_answer(nullptr);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
    KilnUiGameHudApi t = table();
    t.header.size = offsetof(KilnUiGameHudApi, parts);  // 24: prepare and set_hints only
    t.parts = reinterpret_cast<decltype(t.parts)>(0x1);  // would crash if it were called
    a = hud_parts_answer(&t);
    CHECK_FALSE(a.ok);
    CHECK(a.error.find("older") != std::string::npos);
    CHECK(a.error.find("24") != std::string::npos);
    CHECK(g.asked == 0);
    a = hud_edit_answer(&t, {});
    CHECK_FALSE(a.ok);
    CHECK(g.edit_calls == 0);
}

TEST_CASE("hud_edit: sets exactly the list, an empty list clears, a refusal is named") {
    KilnUiGameHudApi t = table();
    std::vector<KilnUiGameHudPartEdit> e(1);
    e[0].id = 2;
    e[0].dx = 4;
    e[0].scale = 1;
    HudAnswer a = hud_edit_answer(&t, e);
    REQUIRE(a.ok);
    CHECK(g.kept.size() == 1);
    CHECK(g.kept[0].id == 2);
    const json::Value v = reply_of("{" + a.members + "}");
    CHECK(v.get("result")->s == "OK");
    CHECK(v.get("count")->n == 1);
    a = hud_edit_answer(&t, {});
    REQUIRE(a.ok);
    CHECK(g.kept.empty());
    g.edit_result = KILN_ERR_INVALID_ARGUMENT;
    a = hud_edit_answer(&t, e);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "bad_request");
    CHECK(a.error.find("INVALID_ARGUMENT") != std::string::npos);
    g.edit_result = KILN_ERR_UNAVAILABLE;
    a = hud_edit_answer(&t, e);
    CHECK(a.code == "unavailable");
    CHECK(a.error.find("UNAVAILABLE") != std::string::npos);
}

TEST_CASE("service: hud_parts and hud_edit are listed only with sources, and answer through them") {
    std::vector<std::string> out;
    Output o;
    o.send = [&](ClientId, std::string line, bool) { out.push_back(std::move(line)); };
    o.disconnect = [](ClientId) {};
    {
        Sources s;
        s.now_ms = [] { return uint64_t{1}; };
        Service svc(std::move(s), o);
        svc.on_connect(1);
        svc.on_line(1, R"({"id":1,"cmd":"hud_parts"})");
        REQUIRE(out.size() == 1);
        CHECK(reply_of(out[0]).get("code")->s == "unavailable");  // known, not listed, off here
    }
    out.clear();
    KilnUiGameHudApi t = table();
    Sources s;
    s.now_ms = [] { return uint64_t{1}; };
    s.hud_parts = [&] { return hud_parts_answer(&t); };
    s.hud_edit = [&](const std::vector<KilnUiGameHudPartEdit>& e) { return hud_edit_answer(&t, e); };
    Service svc(std::move(s), o);
    svc.on_connect(1);
    CHECK(command_names(false, false, true) ==
          std::vector<std::string>{"hello", "console", "state", "mods", "log", "wait", "hud_parts", "hud_edit", "quit"});
    svc.on_line(1, R"({"id":1,"cmd":"hello"})");
    CHECK(out.back().find("hud_edit") != std::string::npos);
    svc.on_line(1, R"({"id":2,"cmd":"hud_parts"})");
    REQUIRE(reply_of(out.back()).get("ok"));
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(reply_of(out.back()).get("parts")->arr.size() == 15);
    svc.on_line(1, R"({"id":3,"cmd":"hud_edit","edits":[{"part":"hotbar","dy":-20,"scale":0.8}]})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(reply_of(out.back()).get("result")->s == "OK");
    REQUIRE(g.kept.size() == 1);
    CHECK(g.kept[0].id == 2);
    CHECK(g.kept[0].dy == -20.0f);
    svc.on_line(1, R"({"id":4,"cmd":"hud_edit","edits":[]})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(g.kept.empty());
    const int calls = g.edit_calls;
    svc.on_line(1, R"({"id":5,"cmd":"hud_edit"})");
    CHECK(reply_of(out.back()).get("code")->s == "bad_request");
    svc.on_line(1, R"({"id":6,"cmd":"hud_edit","edits":[{"part":"zzz"}]})");
    CHECK(reply_of(out.back()).get("code")->s == "bad_request");
    CHECK(g.edit_calls == calls);
}
