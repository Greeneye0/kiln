// SPDX-License-Identifier: MIT
#pragma once
// The dev bridge's commands (docs/kiln/devbridge.md), apart from any transport; the shape of EMF's core/bridge/service.h
// (MIT, EMF contributors) with the commands this plugin has: hello, state, wait, log, mods, console, screenshot (where kiln.render can), load_world (where a source is given), quit. The pipe server
// hands it each client's lines and sends what it answers. Everything it reads comes through Sources, so tests run it
// against fakes. Lines may arrive on one thread while answers come back on others (the console runner's worker); it is
// thread-safe, and it never calls a source while holding its own lock.
#include <cstdint>
#include <functional>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include "bars.h"
#include "hud.h"
#include "log_ring.h"

namespace kiln::devbridge {

using ClientId = uint64_t;

// The machine-readable "code" of an error reply.
namespace code {
constexpr const char* kTimeout = "timeout";
constexpr const char* kBusy = "busy";
constexpr const char* kUnavailable = "unavailable";
constexpr const char* kBadRequest = "bad_request";
constexpr const char* kUnknownCommand = "unknown_command";
constexpr const char* kRefused = "refused";
}  // namespace code

// A source's "no": an error code and plain words. Empty error = accepted.
struct Refusal {
    std::string code;
    std::string error;
    bool refused() const { return !error.empty(); }
};

// hello's values. EMF's field names are kept where a counterpart exists: "emf" carries Kiln's version, "api" the ABI
// version, "game_build" the exe's identity ("sha256:<16 hex>", "unknown" when Kiln gave none).
struct HelloInfo {
    std::string kiln_version;
    std::string bridge_version;
    uint32_t api_version = 0;
    std::string exe_sha256;  // full hex, "" = unknown
    bool verified = false;
    bool hooks_enabled = false;
    bool dedicated = false;  // enshrouded_server.exe
    uint32_t pid = 0;
};

// What the console runner reports for one command. status: ran | unknown | refused | needs_world | crashed, or "timeout"
// (the world did not answer in time: an error reply with what there is).
struct ConsoleResult {
    std::string status;
    bool ok = false;           // the command ran to its end without an error (status "ran")
    bool running = false;      // its handler had not finished when the result was written
    std::string error;         // the command's own words, or why it did not run
    std::vector<std::string> lines;
    bool truncated = false;
};

// screenshot (docs/kiln/devbridge.md): the request as EMF's, and what the picture is.
struct ShotOptions {
    bool overlay = true;     // asked for: Kiln's capture never has Kiln's overlay, so the answer says what it did instead
    uint32_t max_width = 0;  // 0 = full size; else scaled down to at most this width (16..16384)
};

struct ShotResult {
    bool ok = false;
    std::string code;   // when not ok: one of code::
    std::string error;  // when not ok
    std::string path;   // the PNG, absolute, UTF-8
    uint32_t width = 0, height = 0;
    bool hdr = false;      // the game's picture was HDR and is mapped to 8-bit sRGB
    bool overlay = false;  // the picture has Kiln's overlay in it (Kiln's captures never do)
    std::string note;      // "" or one plain sentence (the reply's "note")
};

// load_world (docs/kiln/devbridge.md): the request as EMF's, and what the started world is.
struct LoadWorldParams {
    uint32_t slot = 0;        // LOCAL world slot, 1-based (1-10)
    uint32_t character = 0;   // LOCAL character slot, 1-based (1-16)
    std::string expect_name;  // "" = any; else the character's name must be this
    uint32_t timeout_ms = 180000;
    bool test_refuse = false;  // dev check: the guard refuses even the LOCAL pair (the game stays in the menu)
};

struct LoadWorldReply {
    bool ok = false;
    std::string code;   // when not ok: one of code::
    std::string error;  // when not ok
    uint32_t slot = 0, character = 0;
    std::string world, character_name;
    uint64_t ms = 0;  // from the request until the world ran
};

struct Sources {
    HelloInfo hello;
    std::function<uint64_t()> now_ms;
    // Runs `text` as a console line: done(result) once, from any thread, now or later; the runner keeps its own deadline
    // (timeout_ms) and answers "timeout" at it.
    std::function<void(const std::string& text, uint32_t timeout_ms, std::function<void(ConsoleResult)> done)> console;
    // One state snapshot: done(<JSON object>) once, now or later; never called back means "timed out".
    std::function<void(std::function<void(std::string)> done)> state;
    std::function<std::string()> mods;  // the answer's members: "mods":[...] and more, without braces
    LogRing* log = nullptr;             // the log ring (null: log and wait for log are refused)
    std::function<bool()> world_running;
    std::function<bool()> player_exists;
    // Asks the game to close (after this request's reply went out), or why not.
    std::function<Refusal()> quit;
    // Takes one screenshot: done(result) once, from any thread, now or later (the source keeps its own time budget); a
    // Refusal when it cannot start (done is then not called). Not set, or shot_unavailable not empty: the command answers
    // "unavailable" with that reason, and hello does not list it.
    std::function<Refusal(const ShotOptions&, std::function<void(const ShotResult&)> done)> shot_start;
    std::string shot_unavailable;
    // Starts a LOCAL save from the main menu: done(reply) once, from any thread, later (when the world runs, or why it did
    // not); a Refusal when the request is turned down at once (done is then not called). Not set: the command answers
    // "unavailable" and hello does not list it. The source keeps the request's own timeout (timeout_ms); the service only
    // keeps a backstop.
    std::function<Refusal(const LoadWorldParams&, std::function<void(const LoadWorldReply&)> done)> load_world;
    // hud_parts and hud_edit (docs/kiln/devbridge.md): kiln.ui.gamehud's parts, answered at once. Not set: the commands answer
    // "unavailable" and hello does not list them.
    std::function<HudAnswer()> hud_parts;
    std::function<HudAnswer(const std::vector<KilnUiGameHudPartEdit>&)> hud_edit;
    // bars_state and bars_edit (docs/kiln/devbridge.md): kiln.ui.playerbars' bars and bar edits (provisional), answered at once. Not
    // set: the commands answer "unavailable" and hello does not list them.
    std::function<HudAnswer()> bars_state;
    std::function<HudAnswer(const BarsRequest&)> bars_edit;
};

struct Output {
    // A finished JSON line for one client (no newline). Droppable lines (pushed events) may be dropped when the client
    // reads too slowly; replies are not.
    std::function<void(ClientId, std::string line, bool droppable)> send;
    std::function<void(ClientId)> disconnect;
};

constexpr size_t kMaxPendingPerClient = 8;  // requests waiting for an answer; console lines the world has not run
constexpr uint32_t kLoadWorldBackstopMs = 10000;  // the source answers at its own timeout_ms; the service waits this much longer
constexpr uint32_t kConsoleBackstopMs = 5000;  // the runner answers at its own deadline; the service waits this much longer
// (the screenshot's backstop, kShotBackstopMs, is in shot.h)

class Service {
public:
    Service(Sources sources, Output output);
    ~Service();
    Service(const Service&) = delete;
    Service& operator=(const Service&) = delete;

    void on_connect(ClientId c);
    void on_line(ClientId c, std::string_view line);  // one line from the client, without its newline
    void on_too_long(ClientId c);                     // the client sent a line over kMaxLineIn (dropped)
    void on_disconnect(ClientId c);
    // Timeouts, waits and log following. Call often (the pipe thread: every 50 ms and on wake-ups).
    void poll();
    size_t clients() const;

    struct Impl;

private:
    std::shared_ptr<Impl> impl_;  // answers that come back late hold it weakly
};

// The commands, for hello and the error for an unknown one; screenshot only where it can be taken, load_world only where
// a source starts it, hud_parts and hud_edit only where a source is given.
std::vector<std::string> command_names(bool with_screenshot = false, bool with_load_world = false, bool with_hud = false,
                                       bool with_bars = false);

}  // namespace kiln::devbridge
