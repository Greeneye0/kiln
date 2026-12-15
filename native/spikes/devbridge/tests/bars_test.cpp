// SPDX-License-Identifier: MIT
// bars_state and bars_edit against a fake kiln.ui.playerbars table (no game): the request's reading, the answers' JSON, an older
// core's table, and the commands through the service.
#include <doctest.h>

#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "bars.h"
#include "json.h"
#include "protocol.h"
#include "service.h"

using namespace kiln::devbridge;

namespace {

struct Fake {
    uint32_t edits_bits = KILN_UI_PLAYERBARS_EDITS_BARS | KILN_UI_PLAYERBARS_EDITS_PANEL;
    uint32_t ready = 1;
    KilnResult prepare_result = KILN_OK;
    KilnResult edit_result = KILN_OK;
    std::vector<KilnUiPlayerBarEdit> kept;
    bool kept_layout = false;
    KilnUiPlayerBarsLayout layout{};
    int edit_calls = 0;
    KilnOwner owner = 99;
    bool fill_reason_no_nul = false;
};
Fake g;

KilnResult KILN_CALL f_prepare(KilnUiPlayerBarsStatus* st) {
    st->ready = g.ready;
    st->edits = g.edits_bits | (3u << KILN_UI_PLAYERBARS_EDITS_OWNERS_SHIFT);
    if (g.fill_reason_no_nul) std::memset(st->reason, 'x', sizeof st->reason);
    else std::snprintf(st->reason, sizeof st->reason, "ready");
    return g.prepare_result;
}
KilnResult KILN_CALL f_copy(KilnUiPlayerBarSnapshot* out, uint32_t cap, uint32_t* count, uint64_t* frame) {
    for (uint32_t i = 0; i < cap && i < KILN_UI_PLAYERBAR_COUNT; ++i) {
        out[i] = KilnUiPlayerBarSnapshot{};
        out[i].size = sizeof(KilnUiPlayerBarSnapshot);
        out[i].bar = i;
        out[i].flags = i == 0 ? (KILN_UI_PLAYERBAR_SNAP_VISIBLE | KILN_UI_PLAYERBAR_SNAP_SEEN) : KILN_UI_PLAYERBAR_SNAP_SEEN;
        out[i].value = 80;
        out[i].max = 100;
        out[i].canvas_x = 54.5f;
        out[i].canvas_y = 43.5f;
        out[i].canvas_w = 320;
        out[i].canvas_h = 18;
        out[i].frame = 7;
        if (i == 2) out[i].flags |= KILN_UI_PLAYERBAR_SNAP_EDITED;
    }
    *count = cap < KILN_UI_PLAYERBAR_COUNT ? cap : KILN_UI_PLAYERBAR_COUNT;
    if (frame) *frame = 7;
    return KILN_OK;
}
KilnResult KILN_CALL f_edit(KilnOwner owner, const KilnUiPlayerBarEdit* e, uint32_t n, const KilnUiPlayerBarsLayout* l) {
    ++g.edit_calls;
    g.owner = owner;
    if (g.edit_result == KILN_OK) {
        g.kept.assign(e, e + n);
        g.kept_layout = l != nullptr;
        if (l) g.layout = *l;
    }
    return g.edit_result;
}
KilnUiPlayerBarsApi table() {
    g = Fake{};
    KilnUiPlayerBarsApi t{};
    t.header = {sizeof(KilnUiPlayerBarsApi), KILN_UI_PLAYERBARS_VERSION};
    t.prepare = &f_prepare;
    t.copy = &f_copy;
    t.set_bar_edits = &f_edit;
    return t;
}

json::Value parse(const char* s) {
    auto r = json::parse(s);
    REQUIRE(r.value.has_value());
    return *r.value;
}
json::Value reply_of(const std::string& line) { return parse(line.c_str()); }

}  // namespace

TEST_CASE("bars: names, numbers and colours") {
    CHECK(std::string(bar_name(0)) == "health");
    CHECK(std::string(bar_name(3)) == "focus");
    CHECK(std::string(bar_name(4)) == "");
    CHECK(bar_id(parse("\"Mana\"")) == 1u);
    CHECK(bar_id(parse("\"2\"")) == 2u);
    CHECK(bar_id(parse("0")) == 0u);
    CHECK_FALSE(bar_id(parse("4")));
    CHECK_FALSE(bar_id(parse("-1")));
    CHECK_FALSE(bar_id(parse("0.5")));
    CHECK_FALSE(bar_id(parse("\"12\"")));
    CHECK_FALSE(bar_id(parse("true")));
    CHECK(parse_bar_colour(parse("\"#336699\"")) == 0x33669900u);
    CHECK(parse_bar_colour(parse("\"336699ff\"")) == 0x336699ffu);
    CHECK(parse_bar_colour(parse("\"#AABBCC80\"")) == 0xaabbcc80u);
    CHECK_FALSE(parse_bar_colour(parse("\"#33669\"")));
    CHECK_FALSE(parse_bar_colour(parse("\"#33669z\"")));
    CHECK_FALSE(parse_bar_colour(parse("123")));
}

TEST_CASE("bars: a request's reading, defaults for what is missing") {
    BarsRequest r;
    std::string err;
    REQUIRE(parse_bars_request(parse(R"({"bars":[{"bar":"health","dx":12,"dy":-3.5,"fill":"#2040a0"},{"bar":1,"hidden":true},
                                   {"bar":"stamina","empty":"#000000c0","damage":"ff0000","heal":"#00ff00","fill_end":"#ffffff"}],
                                   "order":["stamina","mana","health"],"panel":"#336699ff","status_up":true})"), &r, &err));
    REQUIRE(r.edits.size() == 3);
    CHECK(r.edits[0].bar == 0);
    CHECK(r.edits[0].dx == 12.0f);
    CHECK(r.edits[0].dy == -3.5f);
    CHECK(r.edits[0].flags == (KILN_UI_PLAYERBAR_EDIT_FILL_SET | KILN_UI_PLAYERBAR_EDIT_PLACE_SET));
    CHECK(r.edits[0].fill == 0x2040a000u);
    CHECK(r.edits[1].bar == 1);
    CHECK(r.edits[1].flags == (KILN_UI_PLAYERBAR_EDIT_HIDDEN | KILN_UI_PLAYERBAR_EDIT_PLACE_SET));
    CHECK(r.edits[2].flags == (KILN_UI_PLAYERBAR_EDIT_EMPTY_SET | KILN_UI_PLAYERBAR_EDIT_DAMAGE_SET | KILN_UI_PLAYERBAR_EDIT_HEAL_SET |
                               KILN_UI_PLAYERBAR_EDIT_FILL_END_SET));
    CHECK(r.edits[2].empty == 0x000000c0u);
    CHECK(r.edits[2].damage == 0xff000000u);
    CHECK(r.edits[2].heal == 0x00ff0000u);
    CHECK(r.edits[2].fill_end == 0xffffff00u);
    CHECK(r.has_layout);
    CHECK((r.layout.order[0] == 2 && r.layout.order[1] == 1 && r.layout.order[2] == 0));
    CHECK(r.layout.flags == (KILN_UI_PLAYERBARS_LAYOUT_ORDER_SET | KILN_UI_PLAYERBARS_LAYOUT_PANEL_COLOR_SET |
                             KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET | KILN_UI_PLAYERBARS_LAYOUT_STATUS_UP));
    CHECK_FALSE(r.owner_plugin);
    CHECK(r.layout.panel == 0x336699ffu);
    // bars alone: no layout; an empty list clears; status_up false names the layout (the order stays the game's)
    REQUIRE(parse_bars_request(parse(R"({"bars":[]})"), &r, &err));
    CHECK(r.edits.empty());
    CHECK_FALSE(r.has_layout);
    REQUIRE(parse_bars_request(parse(R"({"bars":[],"status_up":false})"), &r, &err));
    CHECK(r.has_layout);
    CHECK((r.layout.order[0] == 0 && r.layout.order[1] == 0 && r.layout.order[2] == 0 &&
           r.layout.flags == KILN_UI_PLAYERBARS_LAYOUT_STATUS_SET));  // status said off; no order
    REQUIRE(parse_bars_request(parse(R"({"owner":"plugin","bars":[]})"), &r, &err));
    CHECK(r.owner_plugin);
    REQUIRE(parse_bars_request(parse(R"({"owner":0,"bars":[]})"), &r, &err));
    CHECK_FALSE(r.owner_plugin);
    // a bar named with colours only is not placed
    REQUIRE(parse_bars_request(parse(R"({"bars":[{"bar":"mana","heal":"#00ff00"}]})"), &r, &err));
    CHECK(r.edits[0].flags == KILN_UI_PLAYERBAR_EDIT_HEAL_SET);
}

TEST_CASE("bars: a bad request says where") {
    BarsRequest r;
    std::string err;
    CHECK_FALSE(parse_bars_request(parse("{}"), &r, &err));
    CHECK(err.find("array") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":{}})"), &r, &err));
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[1]})"), &r, &err));
    CHECK(err.find("bars[0]") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[{"bar":"health"},{"dx":1}]})"), &r, &err));
    CHECK(err.find("bars[1]") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[{"bar":"focus"}]})"), &r, &err));
    CHECK(err.find("focus") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[{"bar":"mana","dx":"1"}]})"), &r, &err));
    CHECK(err.find("dx") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[{"bar":"mana","hidden":1}]})"), &r, &err));
    CHECK(err.find("hidden") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[{"bar":"mana","fill":"red"}]})"), &r, &err));
    CHECK(err.find("fill") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"order":["health","mana"]})"), &r, &err));
    CHECK(err.find("order") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"order":["health","mana","focus"]})"), &r, &err));
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"panel":"nope"})"), &r, &err));
    CHECK(err.find("panel") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"owner":5})"), &r, &err));
    CHECK(err.find("owner") != std::string::npos);
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"owner":"kiln"})"), &r, &err));
    CHECK_FALSE(parse_bars_request(parse(R"({"bars":[],"status_up":1})"), &r, &err));
    CHECK(err.find("status_up") != std::string::npos);
}

TEST_CASE("bars_state: prepare, then the four bars and what the edits can do") {
    KilnUiPlayerBarsApi t = table();
    const HudAnswer a = bars_state_answer(&t);
    REQUIRE(a.ok);
    const json::Value v = reply_of("{" + a.members + "}");
    CHECK(v.get("ready")->b);
    CHECK(v.get("frame")->n == 7);
    CHECK(v.get("edits")->get("table")->b);
    CHECK(v.get("edits")->get("bits")->n == 3);
    CHECK(v.get("edits")->get("owners")->n == 3);
    CHECK(v.get("edits")->get("bars")->b);
    CHECK(v.get("edits")->get("panel")->b);
    const json::Value* bars = v.get("bars");
    REQUIRE(bars->arr.size() == 4);
    CHECK(bars->arr[0].get("name")->s == "health");
    CHECK(bars->arr[0].get("visible")->b);
    CHECK_FALSE(bars->arr[1].get("visible")->b);
    CHECK(bars->arr[2].get("edited")->b);
    CHECK_FALSE(bars->arr[0].get("edited")->b);
    CHECK(bars->arr[0].get("x")->n == 54.5);
    CHECK(bars->arr[0].get("max")->n == 100);
    CHECK(bars->arr[3].get("name")->s == "focus");
    // nothing installed yet
    g.edits_bits = 0;
    const json::Value none = reply_of("{" + bars_state_answer(&t).members + "}");
    CHECK(none.get("edits")->get("bits")->n == 0);
    CHECK_FALSE(none.get("edits")->get("bars")->b);
    // an older core's table: the bars are there, the edits are not
    t.header.size = offsetof(KilnUiPlayerBarsApi, set_bar_edits);
    t.set_bar_edits = reinterpret_cast<decltype(t.set_bar_edits)>(0x1);  // would crash if it were called
    g.edits_bits = 3;
    const json::Value old = reply_of("{" + bars_state_answer(&t).members + "}");
    CHECK_FALSE(old.get("edits")->get("table")->b);
    CHECK(old.get("edits")->get("bits")->n == 0);
    CHECK(old.get("bars")->arr.size() == 4);
}

TEST_CASE("bars_state: prepare refused, or no table, is unavailable with the reason") {
    KilnUiPlayerBarsApi t = table();
    g.prepare_result = KILN_ERR_UNAVAILABLE;
    HudAnswer a = bars_state_answer(&t);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
    CHECK(a.error.find("UNAVAILABLE") != std::string::npos);
    a = bars_state_answer(nullptr);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
}

TEST_CASE("bars_edit: sets exactly the request, nothing clears, a refusal is named") {
    KilnUiPlayerBarsApi t = table();
    BarsRequest r;
    std::string err;
    REQUIRE(parse_bars_request(parse(R"({"bars":[{"bar":"mana","dx":4}],"panel":"#112233"})"), &r, &err));
    HudAnswer a = bars_edit_answer(&t, 0, r);
    REQUIRE(a.ok);
    CHECK(g.owner == 0);
    CHECK(g.kept.size() == 1);
    a = bars_edit_answer(&t, 42, r);
    REQUIRE(a.ok);
    CHECK(g.owner == 42);
    CHECK(reply_of("{" + a.members + "}").get("owners")->n == 3);
    a = bars_edit_answer(&t, 0, r);
    CHECK(g.kept[0].bar == 1);
    CHECK(g.kept_layout);
    CHECK(g.layout.panel == 0x11223300u);
    const json::Value v = reply_of("{" + a.members + "}");
    CHECK(v.get("result")->s == "OK");
    CHECK(v.get("count")->n == 1);
    CHECK(v.get("layout")->b);
    CHECK(v.get("bars")->b);
    CHECK(v.get("panel")->b);
    REQUIRE(parse_bars_request(parse(R"({"bars":[]})"), &r, &err));
    a = bars_edit_answer(&t, 0, r);
    REQUIRE(a.ok);
    CHECK(g.kept.empty());
    CHECK_FALSE(g.kept_layout);
    g.edit_result = KILN_ERR_INVALID_ARGUMENT;
    a = bars_edit_answer(&t, 0, r);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "bad_request");
    CHECK(a.error.find("INVALID_ARGUMENT") != std::string::npos);
    g.edit_result = KILN_ERR_UNAVAILABLE;
    a = bars_edit_answer(&t, 0, r);
    CHECK(a.code == "unavailable");
    CHECK(a.error.find("UNAVAILABLE") != std::string::npos);
    g.edit_result = KILN_ERR_BUFFER_TOO_SMALL;
    a = bars_edit_answer(&t, 0, r);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "refused");
    CHECK(a.error.find("BUFFER_TOO_SMALL") != std::string::npos);
    g.edit_result = KILN_ERR_REVOKED;
    a = bars_edit_answer(&t, 0, r);
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
    CHECK(a.error.find("REVOKED") != std::string::npos);
    // a non-NUL-terminated status->reason buffer stays bounded to KILN_UI_PLAYERBARS_REASON_MAX
    g.edit_result = KILN_OK;
    g.fill_reason_no_nul = true;
    a = bars_edit_answer(&t, 0, r);
    REQUIRE(a.ok);
    CHECK(reply_of("{" + a.members + "}").get("reason")->s.size() == KILN_UI_PLAYERBARS_REASON_MAX);
    g.prepare_result = KILN_ERR_UNAVAILABLE;
    a = bars_state_answer(&t);
    CHECK_FALSE(a.ok);
    CHECK(a.error.find(std::string(KILN_UI_PLAYERBARS_REASON_MAX, 'x')) != std::string::npos);
}

TEST_CASE("bars_edit: no table, or an older core's table, answers a clear error and calls nothing") {
    HudAnswer a = bars_edit_answer(nullptr, 0, BarsRequest{});
    CHECK_FALSE(a.ok);
    CHECK(a.code == "unavailable");
    KilnUiPlayerBarsApi t = table();
    t.header.size = offsetof(KilnUiPlayerBarsApi, set_bar_edits);  // the table before the bar edits
    t.set_bar_edits = reinterpret_cast<decltype(t.set_bar_edits)>(0x1);
    a = bars_edit_answer(&t, 0, BarsRequest{});
    CHECK_FALSE(a.ok);
    CHECK(a.error.find("older") != std::string::npos);
    CHECK(g.edit_calls == 0);
}

TEST_CASE("service: bars_state and bars_edit are listed only with sources, and answer through them") {
    std::vector<std::string> out;
    Output o;
    o.send = [&](ClientId, std::string line, bool) { out.push_back(std::move(line)); };
    o.disconnect = [](ClientId) {};
    {
        Sources s;
        s.now_ms = [] { return uint64_t{1}; };
        Service svc(std::move(s), o);
        svc.on_connect(1);
        svc.on_line(1, R"({"id":1,"cmd":"bars_state"})");
        REQUIRE(out.size() == 1);
        CHECK(reply_of(out[0]).get("code")->s == "unavailable");  // known, not listed, off here
    }
    out.clear();
    KilnUiPlayerBarsApi t = table();
    Sources s;
    s.now_ms = [] { return uint64_t{1}; };
    s.bars_state = [&] { return bars_state_answer(&t); };
    s.bars_edit = [&](const BarsRequest& r) { return bars_edit_answer(&t, r.owner_plugin ? KilnOwner{7} : KilnOwner{0}, r); };
    Service svc(std::move(s), o);
    svc.on_connect(1);
    CHECK(command_names(false, false, false, true) ==
          std::vector<std::string>{"hello", "console", "state", "mods", "log", "wait", "bars_state", "bars_edit", "quit"});
    svc.on_line(1, R"({"id":1,"cmd":"hello"})");
    CHECK(out.back().find("bars_edit") != std::string::npos);
    svc.on_line(1, R"({"id":2,"cmd":"bars_state"})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(reply_of(out.back()).get("bars")->arr.size() == 4);
    svc.on_line(1, R"({"id":3,"cmd":"bars_edit","bars":[{"bar":"stamina","dy":-20,"fill":"#ff8800"}],"order":[2,0,1]})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(reply_of(out.back()).get("result")->s == "OK");
    REQUIRE(g.kept.size() == 1);
    CHECK(g.kept[0].bar == 2);
    CHECK(g.kept[0].dy == -20.0f);
    CHECK(g.kept[0].fill == 0xff880000u);
    CHECK(g.owner == 0);
    svc.on_line(1, R"({"id":31,"cmd":"bars_edit","owner":"plugin","bars":[{"bar":"mana","dx":3}]})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(g.owner == 7);
    CHECK(g.layout.order[0] == 2);
    svc.on_line(1, R"({"id":4,"cmd":"bars_edit","bars":[]})");
    CHECK(reply_of(out.back()).get("ok")->b);
    CHECK(g.kept.empty());
    const int calls = g.edit_calls;
    svc.on_line(1, R"({"id":5,"cmd":"bars_edit"})");
    CHECK(reply_of(out.back()).get("code")->s == "bad_request");
    svc.on_line(1, R"({"id":6,"cmd":"bars_edit","bars":[{"bar":"focus"}]})");
    CHECK(reply_of(out.back()).get("code")->s == "bad_request");
    CHECK(g.edit_calls == calls);
}
