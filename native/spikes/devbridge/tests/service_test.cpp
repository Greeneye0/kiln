// SPDX-License-Identifier: MIT
// The commands against fake sources (no pipe, no game): what each one answers, EMF's limits and error codes, and that a
// command this bridge does not have is unknown and not advertised.
#include <doctest.h>

#include <deque>
#include <functional>
#include <string>
#include <vector>

#include "json.h"
#include "protocol.h"
#include "service.h"
#include "shot.h"

using namespace kiln::devbridge;

namespace {

struct Rig {
    uint64_t clock = 1000;
    LogRing ring{50};
    std::vector<std::pair<ClientId, std::string>> sent;
    std::vector<ClientId> kicked;
    bool world = false, player = false;
    std::function<void(std::string)> state_done;  // a state request waiting for its answer
    struct Console {
        std::string text;
        uint32_t timeout;
        std::function<void(ConsoleResult)> done;
    };
    std::deque<Console> consoles;
    Refusal quit_answer;
    int quits = 0;
    Refusal shot_answer;                                    // what shot_start answers (empty: it started)
    int shots = 0;
    ShotOptions shot_opt;                                   // the last request's options
    std::function<void(const ShotResult&)> shot_done;       // the waiting screenshot's answer
    Refusal load_answer;                                    // what load_world answers at once (empty: it started)
    int loads = 0;
    LoadWorldParams load_params;                            // the last request's parameters
    std::function<void(const LoadWorldReply&)> load_done;   // the waiting load_world's answer
    std::unique_ptr<Service> svc;

    Rig() {
        Sources s;
        s.hello.kiln_version = "0.2.0-dev.99";
        s.hello.bridge_version = "kiln-devbridge test";
        s.hello.api_version = 1;
        s.hello.exe_sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        s.hello.verified = true;
        s.hello.hooks_enabled = true;
        s.hello.pid = 4242;
        s.now_ms = [this] { return clock; };
        s.console = [this](const std::string& text, uint32_t timeout, std::function<void(ConsoleResult)> done) {
            consoles.push_back({text, timeout, std::move(done)});
        };
        s.state = [this](std::function<void(std::string)> done) { state_done = std::move(done); };
        s.mods = [] { return std::string(R"("mods":[{"id":"x"}],"sources":{"mods.json":"ok"})"); };
        s.log = &ring;
        s.world_running = [this] { return world; };
        s.player_exists = [this] { return player; };
        s.quit = [this] {
            if (!quit_answer.refused()) ++quits;
            return quit_answer;
        };
        s.shot_start = [this](const ShotOptions& opt, std::function<void(const ShotResult&)> done) {
            if (shot_answer.refused()) return shot_answer;
            ++shots;
            shot_opt = opt;
            shot_done = std::move(done);
            return Refusal{};
        };
        s.load_world = [this](const LoadWorldParams& p, std::function<void(const LoadWorldReply&)> done) {
            if (load_answer.refused()) return load_answer;
            ++loads;
            load_params = p;
            load_done = std::move(done);
            return Refusal{};
        };
        Output o;
        o.send = [this](ClientId c, std::string line, bool) { sent.emplace_back(c, std::move(line)); };
        o.disconnect = [this](ClientId c) { kicked.push_back(c); };
        svc = std::make_unique<Service>(std::move(s), std::move(o));
        svc->on_connect(1);
    }
    json::Value last(ClientId c = 1) {
        for (auto it = sent.rbegin(); it != sent.rend(); ++it)
            if (it->first == c) {
                auto r = json::parse(it->second);
                REQUIRE_MESSAGE(r.value, it->second);
                return *r.value;
            }
        FAIL("nothing was sent");
        return {};
    }
    void say(const std::string& line, ClientId c = 1) { svc->on_line(c, line); }
    void advance(uint64_t ms) {
        clock += ms;
        svc->poll();
    }
};

}  // namespace

TEST_CASE("service hello: EMF's fields, Kiln's values, and exactly the commands this bridge has") {
    Rig r;
    r.say(R"({"id":1,"cmd":"hello"})");
    const auto h = r.last();
    CHECK(h.get("id")->n == 1);
    CHECK(h.get("ok")->b);
    CHECK(h.get("emf")->s == "0.2.0-dev.99");  // the field EMF's client reads; the value is Kiln's version
    CHECK(h.get("kiln")->s == "0.2.0-dev.99");
    CHECK(h.get("bridge")->s == "kiln-devbridge test");
    CHECK(h.get("api")->n == 1);
    CHECK(h.get("game_build")->s == "sha256:0123456789abcdef");
    CHECK(h.get("exe_sha256")->s.size() == 64);
    CHECK(h.get("verified")->b);
    CHECK(h.get("process")->s == "client");
    CHECK(h.get("pid")->n == 4242);
    CHECK(h.get("protocol")->n == 1);
    CHECK(h.get("max_clients")->n == 8);
    CHECK(h.get("events")->arr.empty());
    std::vector<std::string> names;
    for (const auto& c : h.get("commands")->arr) names.push_back(c.s);
    CHECK(names == std::vector<std::string>{"hello", "console", "state", "mods", "log", "wait", "screenshot", "load_world", "quit"});
    CHECK(names == command_names(true, true));
    CHECK(command_names(true) == std::vector<std::string>{"hello", "console", "state", "mods", "log", "wait", "screenshot", "quit"});
    CHECK(command_names() == std::vector<std::string>{"hello", "console", "state", "mods", "log", "wait", "quit"});
}

TEST_CASE("service: EMF's other commands are unknown and say which ones there are") {
    Rig r;
    for (const char* cmd : {"mod_key", "events", "join", "nope"}) {
        r.say(std::string(R"({"id":"q","cmd":")") + cmd + R"("})");
        const auto e = r.last();
        CHECK_FALSE(e.get("ok")->b);
        CHECK(e.get("code")->s == "unknown_command");
        CHECK(e.get("error")->s.find("hello, console, state, mods, log, wait, screenshot, load_world, quit") != std::string::npos);
    }
}

TEST_CASE("service: a hello for a game without an exe identity says unknown") {
    Rig r;
    Sources s;
    s.hello.pid = 1;
    std::vector<std::string> out;
    Output o;
    o.send = [&](ClientId, std::string line, bool) { out.push_back(line); };
    Service svc(s, o);
    svc.on_connect(1);
    svc.on_line(1, R"({"id":1,"cmd":"hello"})");
    REQUIRE(out.size() == 1);
    CHECK(json::parse(out[0]).value->get("game_build")->s == "unknown");
}

TEST_CASE("service state: the snapshot's members and the log's number") {
    Rig r;
    r.ring.push("line");
    r.say(R"({"id":2,"cmd":"state"})");
    CHECK(r.sent.empty());  // waiting for the source
    REQUIRE(r.state_done);
    r.state_done(R"({"side":"client","world":{"status":"none"}})");
    const auto s = r.last();
    CHECK(s.get("ok")->b);
    CHECK(s.get("world")->get("status")->s == "none");
    CHECK(s.get("log_seq")->n == 1);
    r.say(R"({"id":3,"cmd":"state"})");
    r.state_done("not an object");
    CHECK(r.last().get("code")->s == "unavailable");
    r.say(R"({"id":4,"cmd":"state"})");
    r.advance(2500);  // the source never answered
    CHECK(r.last().get("code")->s == "timeout");
}

TEST_CASE("service mods: the source's members are the answer") {
    Rig r;
    r.say(R"({"id":2,"cmd":"mods"})");
    const auto m = r.last();
    CHECK(m.get("ok")->b);
    CHECK(m.get("mods")->arr[0].get("id")->s == "x");
    CHECK(m.get("sources")->get("mods.json")->s == "ok");
}

TEST_CASE("service wait: for the world, for the player, for a log line, with a timeout") {
    Rig r;
    r.say(R"({"id":1,"cmd":"wait","for":"world","timeout_ms":5000})");
    r.say(R"({"id":2,"cmd":"wait","for":"player","timeout_ms":500})");
    r.say(R"({"id":3,"cmd":"wait","for":"log","match":"ready","timeout_ms":5000})");
    CHECK(r.sent.empty());
    r.ring.push("[I] nothing yet");
    r.advance(10);
    CHECK(r.sent.empty());
    r.ring.push("[I] [x] ready now");
    r.advance(10);
    REQUIRE(r.sent.size() == 1);
    CHECK(r.last().get("id")->n == 3);
    CHECK(r.last().get("seq")->n == 2);
    r.world = true;
    r.advance(10);
    CHECK(r.last().get("id")->n == 1);
    r.advance(600);  // the player never came
    CHECK(r.last().get("id")->n == 2);
    CHECK(r.last().get("code")->s == "timeout");
    // the world is already running: answered at once
    r.say(R"({"id":4,"cmd":"wait","for":"world"})");
    CHECK(r.last().get("id")->n == 4);
    CHECK(r.last().get("ok")->b);
    // a wait for log by default only sees lines from now on
    r.ring.push("[I] ready again");
    r.say(R"({"id":5,"cmd":"wait","for":"log","match":"ready","timeout_ms":100})");
    r.advance(10);
    CHECK(r.sent.back().second.find("\"id\":5") == std::string::npos);
    r.say(R"({"id":6,"cmd":"wait","for":"log","match":"ready","since":0,"timeout_ms":100})");
    CHECK(r.last().get("id")->n == 6);  // since 0 reads the ring from its start
    // bad requests
    r.say(R"({"id":7,"cmd":"wait","for":"moon"})");
    CHECK(r.last().get("code")->s == "bad_request");
    r.say(R"({"id":8,"cmd":"wait","for":"log"})");
    CHECK(r.last().get("code")->s == "bad_request");
}

TEST_CASE("service log: the tail, since, missed lines, follow") {
    Rig r;
    for (int i = 1; i <= 120; ++i) r.ring.push("line " + std::to_string(i));  // the ring keeps 50: 71..120
    r.say(R"({"id":1,"cmd":"log"})");  // by default the newest lines (up to 100, here all 50 kept)
    auto l = r.last();
    CHECK(l.get("lines")->arr.size() == 50);
    CHECK(l.get("last")->n == 120);
    CHECK_FALSE(l.get("more")->b);
    CHECK_FALSE(l.get("following")->b);
    CHECK(l.get("missed") == nullptr);
    r.say(R"({"id":2,"cmd":"log","since":10,"max":5})");
    l = r.last();
    CHECK(l.get("lines")->arr.size() == 5);
    CHECK(l.get("lines")->arr[0].get("seq")->n == 71);
    CHECK(l.get("missed")->n == 60);  // 11..70 fell out of the ring
    CHECK(l.get("more")->b);
    r.say(R"({"id":3,"cmd":"log","since":120,"follow":true})");
    l = r.last();
    CHECK(l.get("lines")->arr.empty());
    CHECK(l.get("following")->b);
    r.ring.push("a new line");
    r.advance(10);
    auto e = r.last();
    CHECK(e.get("event")->s == "log");
    CHECK(e.get("seq")->n == 121);
    CHECK(e.get("line")->s == "a new line");
    r.say(R"({"id":4,"cmd":"log","follow":false,"max":1})");
    CHECK_FALSE(r.last().get("following")->b);
    const size_t before = r.sent.size();
    r.ring.push("not pushed any more");
    r.advance(10);
    CHECK(r.sent.size() == before);
    r.say(R"({"id":5,"cmd":"log","max":0})");
    CHECK(r.last().get("code")->s == "bad_request");
}

TEST_CASE("service log: bytes that are not UTF-8 go out as U+FFFD") {
    Rig r;
    r.ring.push("bad \xFF\xFE bytes");
    r.say(R"({"id":1,"cmd":"log","since":0})");
    CHECK(r.last().get("lines")->arr[0].get("line")->s == "bad \xEF\xBF\xBD\xEF\xBF\xBD bytes");
}

TEST_CASE("service console: validation, the runner's answers, needs_world, timeout") {
    Rig r;
    r.say(R"({"id":1,"cmd":"console"})");
    CHECK(r.last().get("code")->s == "bad_request");
    r.say(R"({"id":2,"cmd":"console","text":"a\nb"})");
    CHECK(r.last().get("code")->s == "bad_request");
    r.say(R"({"id":3,"cmd":"console","text":"// hi"})");
    CHECK(r.last().get("code")->s == "bad_request");
    r.say(R"({"id":4,"cmd":"console","text":"x","timeout_ms":0})");
    CHECK(r.last().get("code")->s == "bad_request");
    r.say(std::string(R"({"id":5,"cmd":"console","text":")") + std::string(2001, 'x') + "\"}");
    CHECK(r.last().get("error")->s == "text is longer than 2000 bytes");
    CHECK(r.consoles.empty());

    r.say(R"({"id":6,"cmd":"console","text":"time set 7","timeout_ms":3000})");
    REQUIRE(r.consoles.size() == 1);
    CHECK(r.consoles[0].text == "time set 7");
    CHECK(r.consoles[0].timeout == 3000);
    const size_t n = r.sent.size();
    ConsoleResult ok;
    ok.status = "ran";
    ok.ok = true;
    ok.lines = {"time is 7.0"};
    r.consoles[0].done(ok);
    CHECK(r.sent.size() == n + 1);
    auto a = r.last();
    CHECK(a.get("id")->n == 6);
    CHECK(a.get("ok")->b);
    CHECK(a.get("status")->s == "ran");
    CHECK(a.get("command_ok")->b);
    CHECK(a.get("output")->arr[0].s == "time is 7.0");
    CHECK(a.get("log_seq") != nullptr);

    r.say(R"({"id":7,"cmd":"console","text":"time"})");
    ConsoleResult nw;
    nw.status = "needs_world";
    nw.error = "no world";
    r.consoles[1].done(nw);
    a = r.last();
    CHECK(a.get("ok")->b);  // EMF answers ok with the status
    CHECK(a.get("status")->s == "needs_world");
    CHECK(a.get("error")->s == "no world");

    r.say(R"({"id":8,"cmd":"console","text":"slow"})");
    ConsoleResult to;
    to.status = "timeout";
    to.error = "the world took the line but did not answer in time";
    r.consoles[2].done(to);
    a = r.last();
    CHECK_FALSE(a.get("ok")->b);
    CHECK(a.get("code")->s == "timeout");
    CHECK(a.get("output") != nullptr);  // what there is comes with the error, as EMF does
}

TEST_CASE("service console: a runner that never answers is timed out by the service; a late answer is ignored") {
    Rig r;
    r.say(R"({"id":1,"cmd":"console","text":"x","timeout_ms":1000})");
    r.advance(1000 + kConsoleBackstopMs + 10);
    CHECK(r.last().get("code")->s == "timeout");
    const size_t n = r.sent.size();
    ConsoleResult late;
    late.status = "ran";
    r.consoles[0].done(late);
    CHECK(r.sent.size() == n);
}

TEST_CASE("service console: 8 lines may wait, the ninth is busy, and an answer frees a place") {
    Rig r;
    for (int i = 0; i < 8; ++i) r.say("{\"id\":" + std::to_string(i) + ",\"cmd\":\"console\",\"text\":\"x\"}");
    CHECK(r.consoles.size() == 8);
    r.say(R"({"id":99,"cmd":"console","text":"x"})");
    CHECK(r.last().get("code")->s == "busy");
    ConsoleResult ok;
    ok.status = "ran";
    r.consoles[0].done(ok);
    r.say(R"({"id":100,"cmd":"console","text":"x"})");
    CHECK(r.consoles.size() == 9);
}

TEST_CASE("service: 8 requests waiting per client at most") {
    Rig r;
    for (int i = 0; i < 8; ++i) r.say("{\"id\":" + std::to_string(i) + ",\"cmd\":\"wait\",\"for\":\"world\"}");
    r.say(R"({"id":99,"cmd":"wait","for":"world"})");
    CHECK(r.last().get("code")->s == "busy");
    r.world = true;
    r.advance(1);
    CHECK(r.sent.size() == 9);  // the eight answered, and the busy
}

TEST_CASE("service quit: answered quitting, or why not") {
    Rig r;
    r.say(R"({"id":1,"cmd":"quit"})");
    CHECK(r.last().get("quitting")->b);
    CHECK(r.quits == 1);
    r.quit_answer = Refusal{"unavailable", "the dedicated server is stopped in its own window"};
    r.say(R"({"id":2,"cmd":"quit"})");
    CHECK(r.last().get("code")->s == "unavailable");
}

TEST_CASE("service: five bad lines in a row disconnect; a good one in between starts the count again") {
    Rig r;
    for (int i = 0; i < 4; ++i) r.say("garbage");
    CHECK(r.kicked.empty());
    r.say(R"({"id":1,"cmd":"hello"})");
    for (int i = 0; i < 4; ++i) r.say("{}");  // no id, no cmd
    CHECK(r.kicked.empty());
    r.say("[1]");
    CHECK(r.kicked == std::vector<ClientId>{1});
    CHECK(r.last().get("error")->s.find("5 bad lines in a row: disconnected") != std::string::npos);
}

TEST_CASE("service: a line over the limit counts as a bad line; blank lines and CRLF are fine") {
    Rig r;
    r.svc->on_too_long(1);
    CHECK(r.last().get("error")->s == "the line is longer than 64 KiB");
    const size_t n = r.sent.size();
    r.say("");
    r.say("   \r");
    CHECK(r.sent.size() == n);
    r.say("{\"id\":1,\"cmd\":\"hello\"}\r");
    CHECK(r.last().get("ok")->b);
    r.say(R"({"id":"a very long id )" + std::string(300, 'x') + R"(","cmd":"hello"})");
    CHECK(r.last().get("error")->s == "id is longer than 200 bytes");
}

TEST_CASE("service: a client that leaves takes its waiting requests with it") {
    Rig r;
    r.say(R"({"id":1,"cmd":"wait","for":"world","timeout_ms":100})");
    r.svc->on_disconnect(1);
    r.advance(500);
    CHECK(r.sent.empty());
    CHECK(r.svc->clients() == 0);
    r.say(R"({"id":2,"cmd":"hello"})");  // a line from a client that is gone is ignored
    CHECK(r.sent.empty());
}

// ---- screenshot ----

namespace {

ShotResult good_shot() {
    ShotResult s;
    s.ok = true;
    s.path = "C:\\game\\kiln\\state\\devbridge-screens\\shot-20261209-101530-1.png";
    s.width = 1280;
    s.height = 720;
    return s;
}

}  // namespace

TEST_CASE("service screenshot: hello lists it only where it can be taken, and elsewhere the command says why not") {
    {  // no source at all: not listed, "unavailable"
        Sources s;
        std::vector<std::string> out;
        Output o;
        o.send = [&](ClientId, std::string line, bool) { out.push_back(line); };
        Service svc(s, o);
        svc.on_connect(1);
        svc.on_line(1, R"({"id":1,"cmd":"hello"})");
        svc.on_line(1, R"({"id":2,"cmd":"screenshot"})");
        REQUIRE(out.size() == 2);
        const auto h = *json::parse(out[0]).value;
        for (const auto& c : h.get("commands")->arr) CHECK(c.s != "screenshot");
        const auto e = *json::parse(out[1]).value;
        CHECK_FALSE(e.get("ok")->b);
        CHECK(e.get("code")->s == "unavailable");
    }
    {  // a source that says why it is off here
        Sources s;
        s.shot_start = [](const ShotOptions&, std::function<void(const ShotResult&)>) { return Refusal{}; };
        s.shot_unavailable = "a dedicated server has no screen";
        std::vector<std::string> out;
        Output o;
        o.send = [&](ClientId, std::string line, bool) { out.push_back(line); };
        Service svc(s, o);
        svc.on_connect(1);
        svc.on_line(1, R"({"id":1,"cmd":"hello"})");
        svc.on_line(1, R"({"id":2,"cmd":"screenshot"})");
        svc.on_line(1, R"({"id":3,"cmd":"nope"})");
        REQUIRE(out.size() == 3);
        const auto h = *json::parse(out[0]).value;
        for (const auto& c : h.get("commands")->arr) CHECK(c.s != "screenshot");
        const auto e = *json::parse(out[1]).value;
        CHECK(e.get("code")->s == "unavailable");
        CHECK(e.get("error")->s == "a dedicated server has no screen");
        CHECK(json::parse(out[2]).value->get("error")->s.find("wait, quit)") != std::string::npos);  // not in the list
    }
}

TEST_CASE("service screenshot: the request is checked as EMF checks it, and nothing starts on a bad one") {
    Rig r;
    struct Case {
        const char* line;
        const char* error;
    };
    for (const Case& c : {Case{R"({"id":1,"cmd":"screenshot","overlay":"yes"})", "overlay must be true or false"},
                          Case{R"({"id":1,"cmd":"screenshot","overlay":1})", "overlay must be true or false"},
                          Case{R"({"id":1,"cmd":"screenshot","max_width":15})", "max_width must be a whole number from 16 to 16384"},
                          Case{R"({"id":1,"cmd":"screenshot","max_width":16385})", "max_width must be a whole number from 16 to 16384"},
                          Case{R"({"id":1,"cmd":"screenshot","max_width":100.5})", "max_width must be a whole number from 16 to 16384"},
                          Case{R"({"id":1,"cmd":"screenshot","max_width":"640"})", "max_width must be a whole number from 16 to 16384"},
                          Case{R"({"id":1,"cmd":"screenshot","max_width":null})", "max_width must be a whole number from 16 to 16384"},
                          Case{R"({"id":1,"cmd":"screenshot","path":"C:\\x.png"})", "screenshot takes no path"}}) {
        r.say(c.line);
        const auto e = r.last();
        INFO(c.line);
        CHECK_FALSE(e.get("ok")->b);
        CHECK(e.get("code")->s == "bad_request");
        CHECK(e.get("error")->s.find(c.error) != std::string::npos);
    }
    CHECK(r.shots == 0);
}

TEST_CASE("service screenshot: the options reach the source, the defaults are EMF's, and the reply has EMF's fields") {
    Rig r;
    r.say(R"({"id":1,"cmd":"screenshot"})");
    CHECK(r.shots == 1);
    CHECK(r.shot_opt.overlay);  // EMF's default
    CHECK(r.shot_opt.max_width == 0);
    CHECK(r.sent.empty());  // waiting for the source
    ShotResult g = good_shot();
    g.hdr = true;
    r.shot_done(g);
    auto a = r.last();
    CHECK(a.get("ok")->b);
    CHECK(a.get("id")->n == 1);
    CHECK(a.get("path")->s == g.path);
    CHECK(a.get("width")->n == 1280);
    CHECK(a.get("height")->n == 720);
    CHECK(a.get("hdr")->b);
    CHECK_FALSE(a.get("overlay")->b);
    CHECK(a.get("note") == nullptr);

    r.say(R"({"id":2,"cmd":"screenshot","overlay":false,"max_width":640})");
    CHECK(r.shots == 2);
    CHECK_FALSE(r.shot_opt.overlay);
    CHECK(r.shot_opt.max_width == 640);
    g.note = "Kiln's capture never has Kiln's overlay";
    r.shot_done(g);
    a = r.last();
    CHECK(a.get("note")->s == g.note);

    r.say(R"({"id":3,"cmd":"screenshot","max_width":16})");
    CHECK(r.shot_opt.max_width == 16);
    r.say(R"({"id":4,"cmd":"screenshot","max_width":16384})");  // busy: the third has not answered
    CHECK(r.last().get("code")->s == "busy");
}

TEST_CASE("service screenshot: one at a time, whoever asks, and a finished one makes room") {
    Rig r;
    r.svc->on_connect(2);
    r.say(R"({"id":1,"cmd":"screenshot"})");
    REQUIRE(r.shots == 1);
    r.say(R"({"id":2,"cmd":"screenshot"})", 1);  // the same client
    auto e = r.last(1);
    CHECK(e.get("id")->n == 2);
    CHECK(e.get("code")->s == "busy");
    r.say(R"({"id":"b","cmd":"screenshot"})", 2);  // another client
    e = r.last(2);
    CHECK(e.get("code")->s == "busy");
    CHECK(e.get("error")->s.find("another screenshot") != std::string::npos);
    CHECK(r.shots == 1);
    r.say(R"({"id":3,"cmd":"hello"})", 2);  // everything else still answers
    CHECK(r.last(2).get("ok")->b);
    r.shot_done(good_shot());
    CHECK(r.last(1).get("id")->n == 1);
    CHECK(r.last(1).get("ok")->b);
    r.say(R"({"id":5,"cmd":"screenshot"})", 2);
    CHECK(r.shots == 2);
}

TEST_CASE("service screenshot: errors come with the source's code and words, and a refusal at the start answers at once") {
    Rig r;
    r.say(R"({"id":1,"cmd":"screenshot"})");
    ShotResult bad;
    bad.ok = false;
    bad.code = "timeout";
    bad.error = "the picture did not arrive within 5 s";
    r.shot_done(bad);
    auto e = r.last();
    CHECK_FALSE(e.get("ok")->b);
    CHECK(e.get("code")->s == "timeout");
    CHECK(e.get("error")->s == bad.error);
    CHECK(e.get("path") == nullptr);

    r.say(R"({"id":2,"cmd":"screenshot"})");
    bad.code = "";
    bad.error = "";
    r.shot_done(bad);
    e = r.last();
    CHECK(e.get("code")->s == "unavailable");  // EMF's default
    CHECK(e.get("error")->s == "the screenshot failed");

    r.shot_answer = Refusal{code::kBusy, "a screenshot is still being written"};
    r.say(R"({"id":3,"cmd":"screenshot"})");
    e = r.last();
    CHECK(e.get("code")->s == "busy");
    CHECK(e.get("error")->s == "a screenshot is still being written");
    r.shot_answer = Refusal{};
    r.say(R"({"id":4,"cmd":"screenshot"})");  // the refused one left nothing pending
    CHECK(r.shots == 3);
}

TEST_CASE("service screenshot: no answer within the backstop is a timeout, and then the next one may start") {
    Rig r;
    r.say(R"({"id":1,"cmd":"screenshot"})");
    r.advance(kShotBackstopMs - 1);
    CHECK(r.sent.empty());
    r.advance(1);
    const auto e = r.last();
    CHECK(e.get("code")->s == "timeout");
    CHECK(e.get("error")->s.find("30 s") != std::string::npos);
    r.shot_done(good_shot());  // a late answer is dropped
    CHECK(r.sent.size() == 1);
    r.say(R"({"id":2,"cmd":"screenshot"})");
    CHECK(r.shots == 2);
}

TEST_CASE("service screenshot: a client that leaves takes its waiting request with it, and the answer is dropped") {
    Rig r;
    r.svc->on_connect(2);
    r.say(R"({"id":1,"cmd":"screenshot"})", 2);
    r.svc->on_disconnect(2);
    r.shot_done(good_shot());
    CHECK(r.sent.empty());
}

TEST_CASE("service load_world: hello lists it only with a source, and without one the command says it is off on this build") {
    Sources s;
    std::vector<std::string> out;
    Output o;
    o.send = [&](ClientId, std::string line, bool) { out.push_back(line); };
    Service svc(s, o);
    svc.on_connect(1);
    svc.on_line(1, R"({"id":1,"cmd":"hello"})");
    svc.on_line(1, R"({"id":2,"cmd":"load_world","slot":1,"character":1})");
    svc.on_line(1, R"({"id":3,"cmd":"load_world","character":1})");
    svc.on_line(1, R"({"id":4,"cmd":"nope"})");
    svc.on_line(1, R"({"id":5,"cmd":"load_world","slot":11,"character":1})");
    svc.on_line(1, R"({"id":6,"cmd":"load_world","slot":1,"character":17})");
    REQUIRE(out.size() == 6);
    CHECK(json::parse(out[4]).value->get("code")->s == "bad_request");
    CHECK(json::parse(out[5]).value->get("code")->s == "bad_request");
    const auto h = *json::parse(out[0]).value;
    for (const auto& c : h.get("commands")->arr) CHECK(c.s != "load_world");
    const auto e = *json::parse(out[1]).value;
    CHECK_FALSE(e.get("ok")->b);
    CHECK(e.get("code")->s == "unavailable");
    CHECK(e.get("error")->s == "load_world is off on this build");
    CHECK(json::parse(out[2]).value->get("code")->s == "bad_request");  // a bad request is still named as one
    CHECK(json::parse(out[3]).value->get("error")->s.find("wait, quit)") != std::string::npos);  // not in the list
}

TEST_CASE("service load_world: the request is checked as EMF checks it, and nothing starts on a bad one") {
    Rig r;
    struct Case {
        const char* line;
        const char* error;
    };
    for (const Case& c : {Case{R"({"id":1,"cmd":"load_world"})", "needs \"slot\" and \"character\""},
                          Case{R"({"id":1,"cmd":"load_world","slot":1})", "needs \"slot\" and \"character\""},
                          Case{R"({"id":1,"cmd":"load_world","character":1})", "needs \"slot\" and \"character\""},
                          Case{R"({"id":1,"cmd":"load_world","slot":0,"character":1})", "slot"},
                          Case{R"({"id":1,"cmd":"load_world","slot":"1","character":1})", "slot"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":256})", "character"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":1.5})", "character"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":1,"expect_name":5})", "expect_name"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":1,"timeout_ms":999})", "timeout_ms"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":1,"timeout_ms":600001})", "timeout_ms"},
                          Case{R"({"id":1,"cmd":"load_world","slot":1,"character":1,"test_refuse":"yes"})", "test_refuse"}}) {
        r.say(c.line);
        const auto e = r.last();
        INFO(c.line);
        CHECK_FALSE(e.get("ok")->b);
        CHECK(e.get("code")->s == "bad_request");
        CHECK(e.get("error")->s.find(c.error) != std::string::npos);
    }
    CHECK(r.loads == 0);
}

TEST_CASE("service load_world: the parameters reach the source with EMF's defaults, and the reply comes when the world runs") {
    Rig r;
    r.say(R"({"id":7,"cmd":"load_world","slot":3,"character":2})");
    REQUIRE(r.loads == 1);
    CHECK(r.load_params.slot == 3u);
    CHECK(r.load_params.character == 2u);
    CHECK(r.load_params.expect_name.empty());
    CHECK(r.load_params.timeout_ms == 180000u);
    CHECK_FALSE(r.load_params.test_refuse);
    CHECK(r.sent.empty());  // asynchronous: nothing until the source answers
    r.advance(12000);
    CHECK(r.sent.empty());
    LoadWorldReply ok;
    ok.ok = true;
    ok.slot = 3;
    ok.character = 2;
    ok.world = "My World 3";
    ok.character_name = "Character 2";
    ok.ms = 12109;
    r.load_done(ok);
    const auto a = r.last();
    CHECK(a.get("id")->n == 7);
    CHECK(a.get("ok")->b);
    CHECK(a.get("slot")->n == 3);
    CHECK(a.get("character")->n == 2);
    CHECK(a.get("world")->s == "My World 3");
    CHECK(a.get("character_name")->s == "Character 2");
    CHECK(a.get("ms")->n == 12109);
    r.load_done(ok);  // a second answer is dropped
    CHECK(r.sent.size() == 1);
    r.say(R"({"id":8,"cmd":"load_world","slot":1,"character":1,"expect_name":"Character 2","timeout_ms":5000,"test_refuse":true})");
    REQUIRE(r.loads == 2);
    CHECK(r.load_params.slot == 1u);
    CHECK(r.load_params.expect_name == "Character 2");
    CHECK(r.load_params.timeout_ms == 5000u);
    CHECK(r.load_params.test_refuse);
    r.say(R"({"id":9,"cmd":"load_world","slot":1,"character":1,"timeout_ms":1000})");
    r.say(R"({"id":10,"cmd":"load_world","slot":1,"character":1,"timeout_ms":600000})");
    CHECK(r.loads == 4);
}

TEST_CASE("service load_world: errors come with the source's code and words, and a refusal at the start answers at once") {
    Rig r;
    for (const char* code : {"refused", "unavailable", "timeout", "busy", "bad_request"}) {
        r.say(R"({"id":"a","cmd":"load_world","slot":1,"character":1})");
        LoadWorldReply no;
        no.code = code;
        no.error = std::string("because of ") + code;
        r.load_done(no);
        const auto e = r.last();
        INFO(code);
        CHECK_FALSE(e.get("ok")->b);
        CHECK(e.get("code")->s == code);
        CHECK(e.get("error")->s == std::string("because of ") + code);
    }
    r.say(R"({"id":"b","cmd":"load_world","slot":1,"character":1})");  // no code, no words
    r.load_done(LoadWorldReply{});
    CHECK(r.last().get("code")->s == "unavailable");
    CHECK(r.last().get("error")->s == "the world did not start");
    const size_t before = r.sent.size();
    r.load_answer = Refusal{"busy", "a load_world is already in progress"};
    r.say(R"({"id":"c","cmd":"load_world","slot":1,"character":1})");
    REQUIRE(r.sent.size() == before + 1);
    CHECK(r.last().get("code")->s == "busy");
    CHECK(r.last().get("error")->s == "a load_world is already in progress");
    r.load_answer = Refusal{"", "no code given"};
    r.say(R"({"id":"d","cmd":"load_world","slot":1,"character":1})");
    CHECK(r.last().get("code")->s == "unavailable");
    CHECK(r.loads == 6);
}

TEST_CASE("service load_world: no answer within the request's time and the backstop is a timeout") {
    Rig r;
    r.say(R"({"id":1,"cmd":"load_world","slot":1,"character":1,"timeout_ms":2000})");
    r.advance(2000 + kLoadWorldBackstopMs - 1);
    CHECK(r.sent.empty());
    r.advance(1);
    const auto e = r.last();
    CHECK(e.get("code")->s == "timeout");
    CHECK(e.get("id")->n == 1);
    LoadWorldReply late;
    late.ok = true;
    r.load_done(late);  // a late answer is dropped
    CHECK(r.sent.size() == 1);
}

TEST_CASE("service load_world: a client that leaves takes its waiting request with it, and the answer is dropped") {
    Rig r;
    r.svc->on_connect(2);
    r.say(R"({"id":1,"cmd":"load_world","slot":1,"character":1})", 2);
    r.svc->on_disconnect(2);
    LoadWorldReply ok;
    ok.ok = true;
    r.load_done(ok);
    CHECK(r.sent.empty());
}

TEST_CASE("service load_world: a client may have at most 8 requests waiting, like any other") {
    Rig r;
    for (size_t i = 0; i < kMaxPendingPerClient; ++i) r.say(R"({"id":1,"cmd":"load_world","slot":1,"character":1})");
    CHECK(r.sent.empty());
    r.say(R"({"id":2,"cmd":"load_world","slot":1,"character":1})");
    CHECK(r.last().get("code")->s == "busy");
}
