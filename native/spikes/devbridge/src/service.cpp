// SPDX-License-Identifier: MIT
// Adapted from EMF's core/bridge/service.cpp (MIT, EMF contributors): the same dispatch, limits, error codes, log and
// wait handling; the commands EMF has that need the game's own hooks (events, mod_key, join) are not here, load_world is here but answers through an optional source,
// state, mods and console answer from what the plugin can read through Kiln, and screenshot comes from kiln.render's
// read-back (one at a time; its time budget is the source's, this service only keeps a backstop).
#include "service.h"

#include <chrono>
#include <cstring>
#include <map>
#include <mutex>
#include <optional>

#include "console_file.h"
#include "json_out.h"
#include "menu_start.h"
#include "protocol.h"
#include "shot.h"

namespace kiln::devbridge {

std::vector<std::string> command_names(bool with_screenshot, bool with_load_world, bool with_hud, bool with_bars) {
    std::vector<std::string> k = {"hello", "console", "state", "mods", "log", "wait"};
    if (with_screenshot) k.push_back("screenshot");
    if (with_load_world) k.push_back("load_world");
    if (with_hud) {
        k.push_back("hud_parts");
        k.push_back("hud_edit");
    }
    if (with_bars) {
        k.push_back("bars_state");
        k.push_back("bars_edit");
    }
    k.push_back("quit");
    return k;
}

namespace {

constexpr uint32_t kStateTimeoutMs = 2000;
constexpr size_t kMatchMax = 1000;
constexpr size_t kLogReplyJsonMax = 960 * 1024;
constexpr size_t kLogReadBytes = 960 * 1024;  // log text copied out of the ring per read (under its lock)
constexpr size_t kFollowLinesPerPoll = 500;
constexpr size_t kFollowBytesPerPoll = 512 * 1024;
constexpr size_t kWaitScanLines = 5000;

std::string joined(const std::vector<std::string>& v) {
    std::string s;
    for (const auto& x : v) s += (s.empty() ? "" : ", ") + x;
    return s;
}

std::string strings_json(const std::vector<std::string>& v) {
    std::vector<std::string> q;
    for (const auto& x : v) q.push_back(json_quote(x));
    return json_list(q);
}

uint64_t steady_ms() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}

}  // namespace

struct Service::Impl : std::enable_shared_from_this<Impl> {
    Sources src;
    Output out;
    mutable std::mutex m;

    struct Client {
        int bad = 0;  // bad lines in a row
        bool following = false;
        uint64_t cursor = 0;        // the last log line pushed to a follower
        size_t console_queued = 0;  // console lines whose result has not come (their answer may have timed out)
    };
    std::map<ClientId, Client> clients;

    enum class Kind { Console, State, Wait, Shot, LoadWorld };
    enum class WaitFor { World, Player, Log };
    struct Pending {
        ClientId client = 0;
        std::string id;
        Kind kind = Kind::Console;
        uint64_t deadline = 0;
        // wait
        WaitFor wait_for = WaitFor::World;
        std::string match;
        uint64_t cursor = 0;
    };
    std::map<uint64_t, Pending> pending;
    uint64_t next_no = 1;

    Impl(Sources s, Output o) : src(std::move(s)), out(std::move(o)) {}

    uint64_t now() const { return src.now_ms ? src.now_ms() : steady_ms(); }
    uint64_t log_seq() const { return src.log ? src.log->last_seq() : 0; }

    // ---- sending (never under the lock) ----
    void send(ClientId c, std::string line, bool droppable) {
        if (out.send) out.send(c, std::move(line), droppable);
    }
    void reply_ok(ClientId c, const std::string& id, const std::string& members) {
        std::string line = ok_reply(id, members);
        if (line.size() > kMaxLineOut) line = error_reply(id, code::kRefused, "the reply would be larger than 1 MiB");
        send(c, std::move(line), false);
    }
    void reply_error(ClientId c, const std::string& id, std::string_view code, std::string_view error,
                     const std::string& members = std::string()) {
        std::string line = error_reply(id, code, error, members);
        if (line.size() > kMaxLineOut) line = error_reply(id, code, error);
        send(c, std::move(line), false);
    }
    void bad(ClientId c, const std::string& id, std::string_view error) { reply_error(c, id, code::kBadRequest, error); }
    void push_event(ClientId c, std::string line) {
        if (line.size() <= kMaxLineOut) send(c, std::move(line), true);
    }

    bool known(ClientId c) const {
        const std::lock_guard<std::mutex> l(m);
        return clients.count(c) != 0;
    }

    void bad_line(ClientId c, const std::string& id, const std::string& error) {
        bool cut = false;
        {
            const std::lock_guard<std::mutex> l(m);
            auto it = clients.find(c);
            if (it == clients.end()) return;
            cut = ++it->second.bad >= kBadLinesToDisconnect;
        }
        if (!cut) return bad(c, id, error);
        bad(c, id, error + " (" + std::to_string(kBadLinesToDisconnect) + " bad lines in a row: disconnected)");
        if (out.disconnect) out.disconnect(c);
    }

    // ---- requests waiting for an answer ----
    // Registers `p`; false (after answering the client) when it has too many waiting.
    bool add_pending(ClientId c, Pending p, uint64_t* no) {
        const std::string id = p.id;
        bool busy_shot = false;
        {
            const std::lock_guard<std::mutex> l(m);
            if (!clients.count(c)) return false;
            size_t n = 0;
            bool shot_running = false;
            for (const auto& [k, q] : pending) {
                n += q.client == c;
                shot_running = shot_running || q.kind == Kind::Shot;
            }
            if (p.kind == Kind::Shot && shot_running) {  // one at a time, whoever asked
                busy_shot = true;
                n = kMaxPendingPerClient;
            }
            if (n < kMaxPendingPerClient) {
                *no = next_no++;
                p.client = c;
                pending.emplace(*no, std::move(p));
                return true;
            }
        }
        if (busy_shot) {
            reply_error(c, id, code::kBusy, "another screenshot is still being taken: wait for it");
            return false;
        }
        reply_error(c, id, code::kBusy,
                    "too many requests waiting (" + std::to_string(kMaxPendingPerClient) + "): wait for some answers first");
        return false;
    }
    std::optional<Pending> take(uint64_t no) {
        const std::lock_guard<std::mutex> l(m);
        auto it = pending.find(no);
        if (it == pending.end()) return std::nullopt;
        Pending p = std::move(it->second);
        pending.erase(it);
        return p;
    }

    // ---- console ----
    std::string console_members(const ConsoleResult& r) const {
        JsonObj o;
        if (!r.status.empty() && r.status != "timeout") o.str("status", r.status);
        o.raw("output", strings_json(r.lines));
        if (r.truncated) o.boolean("truncated", true);
        if (r.status == "ran") o.boolean("command_ok", r.ok);
        if (r.running) o.boolean("running", true);
        if (!r.error.empty() && r.status != "timeout") o.str("error", r.error);
        o.num("log_seq", static_cast<double>(log_seq()));
        return o.members();
    }
    void console_finished(ClientId c) {
        const std::lock_guard<std::mutex> l(m);
        auto it = clients.find(c);
        if (it != clients.end() && it->second.console_queued) --it->second.console_queued;
    }
    void console_done(uint64_t no, const ConsoleResult& r) {
        auto p = take(no);
        if (!p) return;
        if (r.status == "timeout")
            return reply_error(p->client, p->id, code::kTimeout,
                               r.error.empty() ? "the world did not run the command in time" : r.error, console_members(r));
        reply_ok(p->client, p->id, console_members(r));
    }

    void do_console(ClientId c, const Request& r) {
        std::optional<std::string> text;
        std::string err;
        uint32_t timeout = 0;
        if (!read_text(r.body, "text", &text, &err)) return bad(c, r.id, err);
        if (!text) return bad(c, r.id, console_file::check_text(""));
        if (const std::string why = console_file::check_text(*text); !why.empty()) return bad(c, r.id, why);
        if (!read_ms(r.body, "timeout_ms", 10000, 1, 120000, &timeout, &err)) return bad(c, r.id, err);
        if (!src.console) return reply_error(c, r.id, code::kUnavailable, "console is not available");
        bool full = false;
        {  // a line whose answer timed out may still wait in the game's folder: those count too
            const std::lock_guard<std::mutex> l(m);
            auto it = clients.find(c);
            if (it == clients.end()) return;
            full = it->second.console_queued >= kMaxPendingPerClient;
            if (!full) ++it->second.console_queued;
        }
        if (full)
            return reply_error(c, r.id, code::kBusy,
                               "8 console lines are still waiting for the world to run them: wait for some");
        Pending p;
        p.id = r.id;
        p.kind = Kind::Console;
        p.deadline = now() + timeout + kConsoleBackstopMs;
        uint64_t no = 0;
        if (!add_pending(c, std::move(p), &no)) {
            console_finished(c);
            return;
        }
        std::weak_ptr<Impl> weak = weak_from_this();
        src.console(*text, timeout, [weak, no, c](ConsoleResult res) {
            if (auto s = weak.lock()) {
                s->console_finished(c);
                s->console_done(no, res);
            }
        });
    }

    // ---- state, mods, hello, quit ----
    void state_done(uint64_t no, const std::string& json) {
        auto p = take(no);
        if (!p) return;
        if (json.size() < 2 || json.front() != '{' || json.back() != '}')
            return reply_error(p->client, p->id, code::kUnavailable, "the state could not be read");
        std::string members = json.substr(1, json.size() - 2);
        members += (members.empty() ? "" : ",") + std::string("\"log_seq\":") + json_number(static_cast<double>(log_seq()));
        reply_ok(p->client, p->id, members);
    }
    void do_state(ClientId c, const Request& r) {
        if (!src.state) return reply_error(c, r.id, code::kUnavailable, "state is not available");
        Pending p;
        p.id = r.id;
        p.kind = Kind::State;
        p.deadline = now() + kStateTimeoutMs;
        uint64_t no = 0;
        if (!add_pending(c, std::move(p), &no)) return;
        std::weak_ptr<Impl> weak = weak_from_this();
        src.state([weak, no](std::string json) {
            if (auto s = weak.lock()) s->state_done(no, json);
        });
    }
    void do_mods(ClientId c, const Request& r) {
        reply_ok(c, r.id, src.mods ? src.mods() : std::string("\"mods\":[]"));
    }
    void do_hello(ClientId c, const Request& r) {
        const HelloInfo& h = src.hello;
        JsonObj o;
        o.str("emf", h.kiln_version).num("api", h.api_version);
        o.str("kiln", h.kiln_version).str("bridge", h.bridge_version);
        o.str("game_build", h.exe_sha256.size() >= 16 ? "sha256:" + h.exe_sha256.substr(0, 16) : std::string("unknown"));
        if (!h.exe_sha256.empty()) o.str("exe_sha256", h.exe_sha256);
        o.boolean("verified", h.verified).boolean("hooks_enabled", h.hooks_enabled);
        o.str("process", h.dedicated ? "dedicated server" : "client").num("pid", h.pid);
        o.num("protocol", kProtocolVersion).raw("commands", strings_json(command_names(shot_listed(), load_world_listed(), hud_listed(), bars_listed())));
        o.raw("events", "[]").num("max_clients", kMaxClients);
        reply_ok(c, r.id, o.members());
    }
    // ---- hud_parts, hud_edit ----
    bool hud_listed() const { return src.hud_parts && src.hud_edit; }
    void hud_reply(ClientId c, const Request& r, const HudAnswer& a) {
        if (!a.ok) return reply_error(c, r.id, a.code.empty() ? code::kUnavailable : a.code, a.error);
        reply_ok(c, r.id, a.members);
    }
    void do_hud_parts(ClientId c, const Request& r) {
        if (!src.hud_parts) return reply_error(c, r.id, code::kUnavailable, "hud_parts is not available");
        hud_reply(c, r, src.hud_parts());
    }
    void do_hud_edit(ClientId c, const Request& r) {
        const json::Value* list = r.body.get("edits");
        if (!list) return bad(c, r.id, "hud_edit needs \"edits\": an array of {\"part\", \"dx\", \"dy\", \"scale\", \"hidden\", \"outline\"} (an empty one clears)");
        std::vector<KilnUiGameHudPartEdit> edits;
        std::string err;
        if (!parse_hud_edits(*list, &edits, &err)) return bad(c, r.id, err);
        if (!src.hud_edit) return reply_error(c, r.id, code::kUnavailable, "hud_edit is not available");
        hud_reply(c, r, src.hud_edit(edits));
    }
    // ---- bars_state, bars_edit ----
    bool bars_listed() const { return src.bars_state && src.bars_edit; }
    void do_bars_state(ClientId c, const Request& r) {
        if (!src.bars_state) return reply_error(c, r.id, code::kUnavailable, "bars_state is not available");
        hud_reply(c, r, src.bars_state());
    }
    void do_bars_edit(ClientId c, const Request& r) {
        BarsRequest request;
        std::string err;
        if (!parse_bars_request(r.body, &request, &err)) return bad(c, r.id, err);
        if (!src.bars_edit) return reply_error(c, r.id, code::kUnavailable, "bars_edit is not available");
        hud_reply(c, r, src.bars_edit(request));
    }
    void do_quit(ClientId c, const Request& r) {
        if (!src.quit) return reply_error(c, r.id, code::kUnavailable, "quit is not available");
        const Refusal no = src.quit();
        if (no.refused()) return reply_error(c, r.id, no.code.empty() ? code::kUnavailable : no.code, no.error);
        reply_ok(c, r.id, "\"quitting\":true");
    }

    // ---- screenshot ----
    bool shot_listed() const { return src.shot_start && src.shot_unavailable.empty(); }
    void shot_done(uint64_t no, const ShotResult& r) {
        auto p = take(no);
        if (!p) return;
        if (!r.ok)
            return reply_error(p->client, p->id, r.code.empty() ? code::kUnavailable : r.code,
                               r.error.empty() ? "the screenshot failed" : r.error);
        JsonObj o;
        o.str("path", r.path).num("width", r.width).num("height", r.height).boolean("hdr", r.hdr).boolean("overlay", r.overlay);
        if (!r.note.empty()) o.str("note", r.note);
        reply_ok(p->client, p->id, o.members());
    }
    void do_screenshot(ClientId c, const Request& r) {
        if (r.body.get("path")) return bad(c, r.id, "screenshot takes no path: pictures always go to kiln/state/devbridge-screens");
        std::string err;
        std::optional<bool> overlay;
        uint32_t max_width = 0;
        if (!read_bool(r.body, "overlay", &overlay, &err)) return bad(c, r.id, err);
        if (!read_ms(r.body, "max_width", 0, 16, 16384, &max_width, &err))
            return bad(c, r.id, "max_width must be a whole number from 16 to 16384");
        if (!src.shot_start) return reply_error(c, r.id, code::kUnavailable, "screenshots are not available");
        if (!src.shot_unavailable.empty()) return reply_error(c, r.id, code::kUnavailable, src.shot_unavailable);
        ShotOptions opt;
        opt.overlay = overlay.value_or(true);
        opt.max_width = max_width;
        Pending p;
        p.id = r.id;
        p.kind = Kind::Shot;
        p.deadline = now() + kShotBackstopMs;
        uint64_t no = 0;
        if (!add_pending(c, std::move(p), &no)) return;
        std::weak_ptr<Impl> weak = weak_from_this();
        const Refusal why = src.shot_start(opt, [weak, no](const ShotResult& res) {
            if (auto s = weak.lock()) s->shot_done(no, res);
        });
        if (!why.refused()) return;
        if (take(no)) reply_error(c, r.id, why.code.empty() ? code::kUnavailable : why.code, why.error);
    }

    // ---- load_world ----
    bool load_world_listed() const { return static_cast<bool>(src.load_world); }
    void load_done(uint64_t no, const LoadWorldReply& r) {
        auto p = take(no);
        if (!p) return;
        if (!r.ok)
            return reply_error(p->client, p->id, r.code.empty() ? code::kUnavailable : r.code,
                               r.error.empty() ? "the world did not start" : r.error);
        JsonObj o;
        o.num("slot", r.slot).num("character", r.character).str("world", r.world);
        o.str("character_name", r.character_name).num("ms", static_cast<double>(r.ms));
        reply_ok(p->client, p->id, o.members());
    }
    void do_load_world(ClientId c, const Request& r) {
        std::string err;
        LoadWorldParams lp;
        std::optional<std::string> name;
        if (!r.body.get("slot") || !r.body.get("character"))
            return bad(c, r.id,
                       "load_world needs \"slot\" and \"character\": LOCAL slots (1-based), e.g. "
                       "{\"cmd\":\"load_world\",\"slot\":1,\"character\":1}");
        if (!read_ms(r.body, "slot", 0, 1, kWorldSlots, &lp.slot, &err)) return bad(c, r.id, err);
        if (!read_ms(r.body, "character", 0, 1, kCharacterSlots, &lp.character, &err)) return bad(c, r.id, err);
        if (!read_text(r.body, "expect_name", &name, &err)) return bad(c, r.id, err);
        if (name) lp.expect_name = *name;
        if (!read_ms(r.body, "timeout_ms", 180000, 1000, 600000, &lp.timeout_ms, &err)) return bad(c, r.id, err);
        std::optional<bool> test_refuse;
        if (!read_bool(r.body, "test_refuse", &test_refuse, &err)) return bad(c, r.id, err);
        lp.test_refuse = test_refuse.value_or(false);
        if (!src.load_world) return reply_error(c, r.id, code::kUnavailable, "load_world is off on this build");
        Pending p;
        p.id = r.id;
        p.kind = Kind::LoadWorld;
        p.deadline = now() + lp.timeout_ms + kLoadWorldBackstopMs;
        uint64_t no = 0;
        if (!add_pending(c, std::move(p), &no)) return;
        std::weak_ptr<Impl> weak = weak_from_this();
        const Refusal why = src.load_world(lp, [weak, no](const LoadWorldReply& res) {
            if (auto s = weak.lock()) s->load_done(no, res);
        });
        if (why.refused() && take(no)) reply_error(c, r.id, why.code.empty() ? code::kUnavailable : why.code, why.error);
    }

    // ---- log ----
    static std::string line_json(const LogRing::Line& l) {
        return JsonObj().num("seq", static_cast<double>(l.seq)).str("line", l.text).text();
    }
    void do_log(ClientId c, const Request& r) {
        if (!src.log) return reply_error(c, r.id, code::kUnavailable, "the log ring is off");
        std::string err;
        std::optional<uint64_t> since;
        std::optional<bool> follow;
        uint32_t max = 0;
        if (!read_seq(r.body, "since", &since, &err)) return bad(c, r.id, err);
        if (!read_ms(r.body, "max", since ? 1000 : 100, 1, 5000, &max, &err)) return bad(c, r.id, err);
        if (!read_bool(r.body, "follow", &follow, &err)) return bad(c, r.id, err);
        uint64_t from = 0;
        if (since) {
            from = *since;
        } else {
            const uint64_t last = src.log->last_seq();
            from = last > max ? last - max : 0;
        }
        const uint64_t first_kept = src.log->first_seq();
        const uint64_t missed = since && first_kept > *since + 1 ? first_kept - *since - 1 : 0;
        bool more = false;
        const auto lines = src.log->after(from, max, kLogReadBytes, &more);
        std::vector<std::string> items;
        size_t bytes = 0;
        uint64_t last = from;
        for (size_t i = 0; i < lines.size(); ++i) {
            std::string item = line_json(lines[i]);
            if (!items.empty() && bytes + item.size() > kLogReplyJsonMax) {
                more = true;
                break;
            }
            bytes += item.size() + 1;
            items.push_back(std::move(item));
            last = lines[i].seq;
        }
        bool following = false;
        {
            const std::lock_guard<std::mutex> l(m);
            auto it = clients.find(c);
            if (it == clients.end()) return;
            if (follow) {
                it->second.following = *follow;
                if (*follow) it->second.cursor = last;  // pushing goes on after what this reply holds
            }
            following = it->second.following;
        }
        JsonObj o;
        o.raw("lines", json_list(items)).num("last", static_cast<double>(last)).boolean("more", more);
        if (missed) o.num("missed", static_cast<double>(missed));
        o.boolean("following", following);
        reply_ok(c, r.id, o.members());
    }

    void pump_followers() {
        if (!src.log) return;
        std::vector<std::pair<ClientId, uint64_t>> followers;
        {
            const std::lock_guard<std::mutex> l(m);
            for (const auto& [id, cl] : clients)
                if (cl.following) followers.emplace_back(id, cl.cursor);
        }
        for (const auto& [id, cursor] : followers) {
            const auto lines = src.log->after(cursor, kFollowLinesPerPoll, kFollowBytesPerPoll);
            if (lines.empty()) continue;
            {
                const std::lock_guard<std::mutex> l(m);
                auto it = clients.find(id);
                if (it == clients.end() || !it->second.following || it->second.cursor != cursor) continue;
                it->second.cursor = lines.back().seq;
            }
            const uint64_t missed = lines[0].seq > cursor + 1 ? lines[0].seq - cursor - 1 : 0;
            for (size_t i = 0; i < lines.size(); ++i) {
                JsonObj e;
                e.str("event", "log").num("seq", static_cast<double>(lines[i].seq)).str("line", lines[i].text);
                if (i == 0 && missed) e.num("missed", static_cast<double>(missed));
                push_event(id, e.text());
            }
        }
    }

    // ---- wait ----
    void do_wait(ClientId c, const Request& r) {
        std::string err;
        std::optional<std::string> what, match;
        std::optional<uint64_t> since;
        uint32_t timeout = 0;
        if (!read_text(r.body, "for", &what, &err)) return bad(c, r.id, err);
        Pending p;
        if (what == "world")
            p.wait_for = WaitFor::World;
        else if (what == "player")
            p.wait_for = WaitFor::Player;
        else if (what == "log")
            p.wait_for = WaitFor::Log;
        else
            return bad(c, r.id, "wait needs \"for\": world, player or log");
        if (!read_ms(r.body, "timeout_ms", 30000, 1, 600000, &timeout, &err)) return bad(c, r.id, err);
        if (p.wait_for == WaitFor::Log) {
            if (!read_text(r.body, "match", &match, &err)) return bad(c, r.id, err);
            if (!match || match->empty()) return bad(c, r.id, "wait for log needs \"match\": the text to look for");
            if (match->size() > kMatchMax) return bad(c, r.id, "match is longer than 1000 bytes");
            if (!read_seq(r.body, "since", &since, &err)) return bad(c, r.id, err);
            if (!src.log) return reply_error(c, r.id, code::kUnavailable, "the log ring is off");
            p.match = *match;
            p.cursor = since ? *since : src.log->last_seq();  // by default only lines from now on
        }
        p.id = r.id;
        p.kind = Kind::Wait;
        p.deadline = now() + timeout;
        uint64_t no = 0;
        if (!add_pending(c, std::move(p), &no)) return;
        check_waits();
    }

    void check_waits() {
        struct W {
            uint64_t no;
            WaitFor what;
            std::string match;
            uint64_t cursor;
        };
        std::vector<W> waits;
        {
            const std::lock_guard<std::mutex> l(m);
            for (const auto& [no, p] : pending)
                if (p.kind == Kind::Wait) waits.push_back({no, p.wait_for, p.match, p.cursor});
        }
        if (waits.empty()) return;
        std::optional<bool> world, player;  // asked once per check
        for (const auto& w : waits) {
            std::string members;
            bool hit = false;
            if (w.what == WaitFor::World) {
                if (!world) world = src.world_running && src.world_running();
                hit = *world;
            } else if (w.what == WaitFor::Player) {
                if (!player) player = src.player_exists && src.player_exists();
                hit = *player;
            } else if (src.log) {
                bool more = false;
                const auto lines = src.log->after(w.cursor, kWaitScanLines, kLogReadBytes, &more);
                uint64_t cursor = w.cursor;
                for (const auto& line : lines) {
                    cursor = line.seq;
                    if (line.text.find(w.match) != std::string::npos) {
                        hit = true;
                        members = JsonObj().num("seq", static_cast<double>(line.seq)).str("line", line.text).members();
                        break;
                    }
                }
                if (!hit && cursor != w.cursor) {
                    const std::lock_guard<std::mutex> l(m);
                    auto it = pending.find(w.no);
                    if (it != pending.end()) it->second.cursor = cursor;
                }
            }
            if (!hit) continue;
            if (auto p = take(w.no)) reply_ok(p->client, p->id, members);
        }
    }

    // ---- timeouts ----
    void expire() {
        const uint64_t t = now();
        std::vector<Pending> expired;
        {
            const std::lock_guard<std::mutex> l(m);
            for (auto it = pending.begin(); it != pending.end();) {
                if (t < it->second.deadline) {
                    ++it;
                } else {
                    expired.push_back(std::move(it->second));
                    it = pending.erase(it);
                }
            }
        }
        for (const auto& p : expired) {
            switch (p.kind) {
                case Kind::Console:
                    reply_error(p.client, p.id, code::kTimeout, "the console did not answer in time (the line may still run later)");
                    break;
                case Kind::State:
                    reply_error(p.client, p.id, code::kTimeout, "the state did not answer within 2 s");
                    break;
                case Kind::Wait: reply_error(p.client, p.id, code::kTimeout, "timed out"); break;
                case Kind::Shot:
                    reply_error(p.client, p.id, code::kTimeout, "the screenshot did not finish within 30 s");
                    break;
                case Kind::LoadWorld:
                    reply_error(p.client, p.id, code::kTimeout, "load_world did not answer in time (the start may still come)");
                    break;
            }
        }
    }

    void dispatch(ClientId c, const Request& r) {
        const std::string& cmd = r.cmd;
        if (cmd == "hello") return do_hello(c, r);
        if (cmd == "console") return do_console(c, r);
        if (cmd == "state") return do_state(c, r);
        if (cmd == "mods") return do_mods(c, r);
        if (cmd == "log") return do_log(c, r);
        if (cmd == "wait") return do_wait(c, r);
        if (cmd == "screenshot") return do_screenshot(c, r);
        if (cmd == "load_world") return do_load_world(c, r);
        if (cmd == "hud_parts") return do_hud_parts(c, r);
        if (cmd == "hud_edit") return do_hud_edit(c, r);
        if (cmd == "bars_state") return do_bars_state(c, r);
        if (cmd == "bars_edit") return do_bars_edit(c, r);
        if (cmd == "quit") return do_quit(c, r);
        reply_error(c, r.id, code::kUnknownCommand,
                    "unknown command '" + cmd + "' (commands: " + joined(command_names(shot_listed(), load_world_listed(), hud_listed(), bars_listed())) + ")");
    }
};

Service::Service(Sources sources, Output output)
    : impl_(std::make_shared<Impl>(std::move(sources), std::move(output))) {}

Service::~Service() = default;

void Service::on_connect(ClientId c) {
    const std::lock_guard<std::mutex> l(impl_->m);
    impl_->clients[c] = Impl::Client{};
}

void Service::on_line(ClientId c, std::string_view line) {
    if (!impl_->known(c)) return;
    while (!line.empty() && (line.back() == '\r' || line.back() == ' ' || line.back() == '\t')) line.remove_suffix(1);
    while (!line.empty() && (line.front() == ' ' || line.front() == '\t')) line.remove_prefix(1);
    if (line.empty()) return;  // a blank line: nothing to answer
    Parsed p = parse_request(line);
    if (!p.request) return impl_->bad_line(c, p.id, p.error);
    {
        const std::lock_guard<std::mutex> l(impl_->m);
        auto it = impl_->clients.find(c);
        if (it == impl_->clients.end()) return;
        it->second.bad = 0;
    }
    impl_->dispatch(c, *p.request);
}

void Service::on_too_long(ClientId c) { impl_->bad_line(c, "null", "the line is longer than 64 KiB"); }

void Service::on_disconnect(ClientId c) {
    const std::lock_guard<std::mutex> l(impl_->m);
    auto it = impl_->clients.find(c);
    if (it == impl_->clients.end()) return;
    impl_->clients.erase(it);
    for (auto p = impl_->pending.begin(); p != impl_->pending.end();)
        p = p->second.client == c ? impl_->pending.erase(p) : std::next(p);
}

void Service::poll() {
    impl_->expire();
    impl_->check_waits();
    impl_->pump_followers();
}

size_t Service::clients() const {
    const std::lock_guard<std::mutex> l(impl_->m);
    return impl_->clients.size();
}

}  // namespace kiln::devbridge
