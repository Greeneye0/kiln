// SPDX-License-Identifier: MIT
// The switch decision from kiln.json's text, the state and mods answers.
#include <doctest.h>

#include <string>

#include "json.h"
#include "state.h"
#include "switch.h"

using namespace kiln::devbridge;

TEST_CASE("switch: kiln.json's developer_debugging is read as the core reads it") {
    auto dd = [](const std::string& text, bool client) { return developer_debugging_from(&text, client); };
    CHECK_FALSE(developer_debugging_from(nullptr, true));  // no file
    CHECK_FALSE(dd("{}", true));
    CHECK(dd(R"({"developer_debugging": true})", true));
    CHECK(dd(R"({"developer_debugging": true})", false));
    CHECK_FALSE(dd(R"({"developer_debugging": false})", true));
    // not true or false: ignored (the core logs a warning and keeps its default, off)
    CHECK_FALSE(dd(R"({"developer_debugging": "yes"})", true));
    CHECK_FALSE(dd(R"({"developer_debugging": 1})", true));
    // the side's section replaces the top level, for its own side only
    CHECK_FALSE(dd(R"({"developer_debugging": true, "client": {"developer_debugging": false}})", true));
    CHECK(dd(R"({"developer_debugging": true, "client": {"developer_debugging": false}})", false));
    CHECK(dd(R"({"server": {"developer_debugging": true}})", false));
    CHECK_FALSE(dd(R"({"server": {"developer_debugging": true}})", true));
    CHECK(dd(R"({"developer_debugging": true, "client": {"developer_debugging": "no"}})", true));  // a bad value keeps what was
    // comments are allowed (the core parses with comments on); an unreadable file is off
    CHECK(dd("{\n // for the lab\n \"developer_debugging\": true /* on */ }", true));
    CHECK_FALSE(dd("{\"developer_debugging\": true", true));
    CHECK_FALSE(dd("[true]", true));
    CHECK_FALSE(dd("", true));
}

TEST_CASE("switch: on only with both, and the reason names what is missing") {
    SwitchState s;
    CHECK_FALSE(s.on());
    CHECK(why_off(s).find("developer_debugging") != std::string::npos);
    CHECK(why_off(s).find("devbridge.on") != std::string::npos);
    s.developer_debugging = true;
    CHECK_FALSE(s.on());
    CHECK(why_off(s).find("developer_debugging") == std::string::npos);
    CHECK(why_off(s).find("devbridge.on") != std::string::npos);
    s.developer_debugging = false;
    s.marker = true;
    CHECK_FALSE(s.on());
    CHECK(why_off(s).find("developer_debugging") != std::string::npos);
    CHECK(why_off(s).find("devbridge.on") == std::string::npos);
    s.developer_debugging = true;
    CHECK(s.on());
    CHECK(why_off(s).empty());
}

TEST_CASE("state: only what Kiln knows is there; the character's storage is unknown") {
    StateSnapshot s;
    auto v = *json::parse(state_json(s)).value;
    CHECK(v.get("side")->s == "client");
    CHECK(v.get("world")->get("status")->s == "none");
    CHECK(v.get("world")->get("kind") == nullptr);
    CHECK(v.get("world")->get("time_of_day_h") == nullptr);
    CHECK(v.get("character")->get("storage")->s == "unknown");
    CHECK(v.get("character")->get("slot") == nullptr);  // no source: no slot and no name
    CHECK(v.get("character")->get("name") == nullptr);
    CHECK(v.get("player")->is(json::Value::Type::Null));
    CHECK(v.get("ticks")->obj.empty());

    s.world_status = "running";
    s.world_kind = "server";
    s.generation = 4;
    s.server_steps = 1200;
    s.client_steps = 1190;
    s.time_of_day_h = 7.5;
    s.player_id = 5;
    s.position = std::array<double, 3>{1.5, -2, 300.25};
    v = *json::parse(state_json(s)).value;
    CHECK(v.get("world")->get("status")->s == "running");
    CHECK(v.get("world")->get("kind")->s == "server");
    CHECK(v.get("world")->get("tick")->n == 1200);
    CHECK(v.get("world")->get("time_of_day_h")->n == 7.5);
    CHECK(v.get("player")->get("id")->n == 5);
    CHECK(v.get("player")->get("position")->get("z")->n == 300.25);
    CHECK(v.get("ticks")->get("client")->get("steps")->n == 1190);
    // a player whose position Kiln could not read has an id and no position (not 0,0,0)
    s.position.reset();
    v = *json::parse(state_json(s)).value;
    CHECK(v.get("player")->get("position") == nullptr);
}

TEST_CASE("state: a character source adds EMF's slot and name; an unknown selection has them null") {
    StateSnapshot s;
    CharacterSelection c;
    c.storage = "local";
    c.slot = 2;
    c.name = "Character 2";
    s.character = c;
    auto v = *json::parse(state_json(s)).value;
    CHECK(v.get("character")->get("storage")->s == "local");
    CHECK(v.get("character")->get("slot")->n == 2);
    CHECK(v.get("character")->get("name")->s == "Character 2");
    c.storage = "steam";
    c.name.reset();  // a record without a readable name
    s.character = c;
    v = *json::parse(state_json(s)).value;
    CHECK(v.get("character")->get("storage")->s == "steam");
    CHECK(v.get("character")->get("slot")->n == 2);
    CHECK(v.get("character")->get("name")->is(json::Value::Type::Null));
    s.character = CharacterSelection{};  // nothing selected
    v = *json::parse(state_json(s)).value;
    CHECK(v.get("character")->get("storage")->s == "unknown");
    CHECK(v.get("character")->get("slot")->is(json::Value::Type::Null));
    CHECK(v.get("character")->get("name")->is(json::Value::Type::Null));
}

TEST_CASE("mods: Kiln's mods.json and kiln-emf's emf.json read into one list") {
    std::vector<ModRecord> mods;
    CHECK(parse_mods(R"({"format":1,"pid":4,"mods":[
        {"id":"a.b","version":"1.0.0","name":"A B","state":"loaded","source":"profile","side":"both"},
        {"id":"off","state":"disabled","reason":"switched off"},
        {"name":"no id"}, 7]})", "kiln", &mods) == "ok");
    REQUIRE(mods.size() == 2);
    CHECK(mods[0].id == "a.b");
    CHECK(mods[0].status == "loaded");
    CHECK(mods[0].enabled);
    CHECK(mods[0].engine == "kiln");
    CHECK_FALSE(mods[1].enabled);
    CHECK(mods[1].reason == "switched off");
    CHECK(parse_mods(R"({"plugin":"kiln-emf","mods":[{"id":"loot","name":"Loot","version":"2.2.3","status":"loaded","enabled":true,"source":"emf","side":"both"}]})",
                     "emf", &mods) == "ok");
    REQUIRE(mods.size() == 3);
    CHECK(mods[2].engine == "emf");
    CHECK(mods[2].status == "loaded");
    const auto list = *json::parse(mods_json(mods)).value;
    CHECK(list.arr.size() == 3);
    CHECK(list.arr[2].get("id")->s == "loot");
    CHECK(list.arr[2].get("engine")->s == "emf");
}

TEST_CASE("mods: half-written, foreign and empty files add nothing") {
    std::vector<ModRecord> mods;
    CHECK(parse_mods("{\"mods\":[{\"id\":", "kiln", &mods) == "not JSON");
    CHECK(parse_mods("[]", "kiln", &mods) == "not JSON");
    CHECK(parse_mods("{}", "kiln", &mods) == "no mods list");
    CHECK(parse_mods(R"({"mods":{}})", "kiln", &mods) == "no mods list");
    CHECK(parse_mods(R"({"mods":[]})", "emf", &mods) == "ok");
    CHECK(mods.empty());
}
