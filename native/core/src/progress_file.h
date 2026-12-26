// SPDX-License-Identifier: MIT
// <game>/kiln/state/progress.json: what a start is doing, from kiln_boot until the game can be used (the launcher draws
// its progress bar and its time estimate from it). The contract is schema/state-progress.schema.json and
// docs/kiln/launcher/contracts.md; the call that lets services, plugins and Kiln.Host report is kiln.progress v2's
// `step` and `mark` (abi/services/kiln_progress.h).
//
// This header is the part that is not Win32, so that a host test runs it (native/core/tests/progress_file_test.cpp):
//  - Model: the plan, the steps begun so far (with when each began and what it took), the state, and the rules: a
//    step that is not the running one or the next in the plan is refused, nothing goes back, nothing changes after
//    ready, idle or failed.
//  - Writer: one writer for the file. A change of step or state is written at once; a change of label, detail or
//    count at most every 250 ms, and the last one is never lost (it is written when its time comes or with the next
//    step change). The writing happens on a thread of the writer's own (or in pump() for a test): a caller only
//    changes the model under a lock and never waits for the disk. A failed write is ignored (on_fail is told once).
//    After a final state (ready, idle, failed) is written, nothing is written again.
// services/progress_file.cpp gives it the clock, the file and the boot's identity.
#pragma once
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"
#include "progress_model.h"  // clip(): the same 255-byte UTF-8-safe cut as the window's text

namespace kiln::progress_file {

using progress::clip;

inline constexpr uint64_t kDetailEveryMs = 250;     // a change of label, detail or count: at most this often
inline constexpr uint64_t kHeartbeatEveryMs = 15000; // unchanged non-empty step report: refresh atMs/mtime at most this often
inline constexpr uint64_t kPartMinMs = 500;      // a part shorter than this is not kept
inline constexpr size_t kMaxParts = 16;          // per step

enum class State { booting, loading, ready, idle, failed };
inline const char* state_name(State s) {
    switch (s) {
        case State::booting: return "booting";
        case State::loading: return "loading";
        case State::ready: return "ready";
        case State::idle: return "idle";
        default: return "failed";
    }
}

// What a call did. ok: taken. refused: not a step of the plan, or not the running one or the next. over: the file's
// life has ended (ready, idle, failed) or it never began.
enum class Result { ok, refused, over };

// kiln.progress `mark` (KILN_PROGRESS_MARK_*): facts the core cannot see itself.
enum class Mark : uint32_t {
    menu = 1,            // client: the main menu (or, a start straight into a world, a world frame) drew (kiln-ui)
    server_started = 2,  // server: Kiln.Host's ServerStarted (the world runs, the mods are loaded): kilnctl's signal
    world_started = 3,   // the game's first world took its first step (kiln-core's tick, any world kind; not in the ABI):
                         // a server's signal when there is no .NET, a client's when the menu's mark never comes
};

// The label a step has when the caller gives none.
inline const char* default_label(std::string_view id) {
    if (id == "start") return "Reading Kiln's settings and the profile";
    if (id == "native-early") return "Loading early native mods";
    if (id == "early-plugins") return "Running the early plugins";
    if (id == "signatures") return "Finding the game's functions";
    if (id == "services") return "Starting Kiln's services";
    if (id == "plugins") return "Starting plugins";
    if (id == "native") return "Starting native mods";
    if (id == "dotnet") return "Starting .NET";
    if (id == "mods") return "Loading the mods";
    if (id == "content") return "Applying the mods' content";
    if (id == "game") return "The game is loading";
    return "";
}

// A DLL by the name a player knows: Kiln's plugins for other loaders by the loader's name ("kiln-shroudforge.dll" ->
// "ShroudForge"), Kiln's own services and plugins without ".dll" ("kiln-vfx.dll" -> "kiln-vfx"), anything else as it is.
inline std::string module_name(std::string_view file) {
    std::string n(file);
    std::string lower = n;
    for (char& c : lower)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    if (lower.size() > 4 && lower.compare(lower.size() - 4, 4, ".dll") == 0) n.resize(n.size() - 4), lower.resize(lower.size() - 4);
    static const std::pair<const char*, const char*> kLoaders[] = {
        {"kiln-shroudforge", "ShroudForge"}, {"kiln-eml", "EML"},           {"kiln-emf", "EMF"},
        {"kiln-set", "SET"},                 {"kiln-shroudlink", "Shroudlink"}, {"kiln-enshwick", "Enshwick"},
        {"kiln-greeneye", "Greeneye"},       {"kiln-flame", "Flame"},       {"kiln-ember", "Ember"},
        {"kiln-shroudtopia", "Shroudtopia"},
    };
    for (const auto& [dll, name] : kLoaders)
        if (lower == dll) return name;
    return n;
}

struct Identity {
    uint32_t pid = 0;
    std::string kiln;     // "0.2.0-dev.27+20261113.2e75c1f"
    std::string side;     // client | server
    std::string started;  // RFC 3339 UTC with milliseconds
};

struct Part {
    std::string label;
    uint64_t took = 0;
};

struct Step {
    std::string id, label, detail;
    uint64_t done = 0, total = 0;
    uint64_t ms = 0;    // began, ms since started
    int64_t took = -1;  // -1: still running
    std::vector<Part> parts;
};

// Not thread-safe: Writer holds its lock around every call.
class Model {
public:
    enum class Change { none, later, now };  // nothing to write; within the 250 ms rule; at once

    Model(Identity who, std::vector<std::string> plan) : who_(std::move(who)), plan_(std::move(plan)) {}

    const std::vector<std::string>& plan() const { return plan_; }
    const std::vector<Step>& steps() const { return steps_; }
    State state() const { return state_; }
    bool final() const { return state_ == State::ready || state_ == State::idle || state_ == State::failed; }
    const std::string& running() const {
        static const std::string none;
        return steps_.empty() ? none : steps_.back().id;
    }

    int index_of(std::string_view id) const {
        for (size_t i = 0; i < plan_.size(); ++i)
            if (plan_[i] == id) return static_cast<int>(i);
        return -1;
    }

    // A step report. The running step: label (empty keeps it), detail (empty clears it) and done/total (both 0 keep
    // them) change. The next step of the plan: the running one ends (tookMs) and this one begins. Anything else is
    // refused.
    Result step(std::string_view id, std::string_view label, std::string_view detail, uint64_t done, uint64_t total,
                uint64_t now, Change* change) {
        *change = Change::none;
        if (final()) return Result::over;
        const int at = index_of(id);
        if (at < 0) return Result::refused;
        if (!steps_.empty() && steps_.back().id == id) {
            Step& s = steps_.back();
            bool changed = false;
            if (!label.empty() && s.label != clip(label)) s.label = clip(label), changed = true;
            if (s.detail != clip(detail)) s.detail = clip(detail), changed = true;
            if ((done || total) && (s.done != done || s.total != total)) s.done = done, s.total = total, changed = true;
            if (changed) *change = Change::later;
            return Result::ok;
        }
        const int next = steps_.empty() ? 0 : index_of(steps_.back().id) + 1;
        if (at != next) return Result::refused;
        end_running(now);
        Step s;
        s.id = std::string(id);
        s.label = label.empty() ? std::string(default_label(id)) : clip(label);
        s.detail = clip(detail);
        s.done = done;
        s.total = total;
        s.ms = now;
        steps_.push_back(std::move(s));
        *change = Change::now;
        try_ready(now);
        return Result::ok;
    }

    // The running step's label and detail, both as given (empty ones too), written at once. Before something that may end the process
    // (a foreign DLL's start), so that the file names it. `was` gets the texts it had.
    Result say(std::string_view label, std::string_view detail, std::pair<std::string, std::string>* was, Change* change) {
        *change = Change::none;
        if (final() || steps_.empty()) return Result::over;
        Step& s = steps_.back();
        if (was) *was = {s.label, s.detail};
        s.label = clip(label);
        s.detail = clip(detail);
        *change = Change::now;
        return Result::ok;
    }

    // A named piece of the running step that took `took` ms (kept from kPartMinMs, at most kMaxParts per step).
    Result part(std::string_view label, uint64_t took, Change* change) {
        *change = Change::none;
        if (final() || steps_.empty()) return Result::over;
        Step& s = steps_.back();
        if (took < kPartMinMs || s.parts.size() >= kMaxParts) return Result::ok;
        s.parts.push_back({clip(label), took});
        *change = Change::later;
        return Result::ok;
    }

    // Kiln's boot is complete: the game goes on loading.
    Result loading(uint64_t now, Change* change) {
        *change = Change::none;
        if (final()) return Result::over;
        if (state_ != State::booting) return Result::ok;
        state_ = State::loading;
        *change = Change::now;
        try_ready(now);
        return Result::ok;
    }

    // A fact the core cannot see itself. The first world is written at once (the file's worldMs): the launcher then
    // knows the game is in use, whatever step of the start never ended.
    Result mark(Mark m, uint64_t now, Change* change) {
        *change = Change::none;
        if (final()) return Result::over;
        const bool first_world = m == Mark::world_started && !world_started_;
        if (m == Mark::menu) menu_ = true;
        else if (m == Mark::server_started) server_started_ = true;
        else if (m == Mark::world_started) world_started_ = true;
        else return Result::refused;
        if (first_world) world_ms_ = now;
        const bool ready = try_ready(now);
        if (ready || first_world) *change = Change::now;
        if (first_world && !ready && who_.side == "client")
            note_ = "progress.json: the game's first world began while the start is at " + waiting_for() +
                    "; it ends once it reaches its last step";
        return Result::ok;
    }

    // What kiln.log should say about the start since the last call (one sentence, or empty), and forget it.
    std::string take_note() { return std::exchange(note_, {}); }

    // Where the start stands, in words: "step mods (Loading the mods)".
    std::string waiting_for() const {
        if (steps_.empty()) return "no step";
        const Step& s = steps_.back();
        std::string w = "step " + s.id + " (" + s.label + ")";
        if (state_ == State::booting) w += ", Kiln's boot not complete";
        return w;
    }

    // idle or failed, with why (one sentence). The running step ends; the file's life ends with it.
    Result finish(State s, std::string_view why, uint64_t now, Change* change) {
        *change = Change::none;
        if (final()) return Result::over;
        if (s != State::idle && s != State::failed && s != State::ready) return Result::refused;
        end_running(now);
        state_ = s;
        why_ = std::string(why);
        final_at_ = now;
        *change = Change::now;
        return Result::ok;
    }

    // Is the start usable? Kiln's boot is complete, Kiln's part is over (the plan's last step, "game", has begun: the mods
    // are loaded and their content applied), and the side's signal has come, before or after that (a signal that comes
    // early is remembered). A client's signal is its main menu, or its first world: a start whose menu mark never comes
    // (another mod's hook over kiln-ui's menu detection) still ends once the game is in a world.
    bool ready_due() const {
        if (state_ != State::loading || steps_.empty() || plan_.empty() || steps_.back().id != plan_.back()) return false;
        return who_.side == "client" ? menu_ || world_started_ : index_of("dotnet") >= 0 ? server_started_ : world_started_;
    }

    // The core's own way past steps of the plan that this start turned out not to have (a second line of defence: the
    // plan is made from the settings that apply, so this is a Kiln bug when it happens). The steps between the running
    // one and `id` that never began are taken out of the plan (the file then says what the start really went through,
    // rather than steps that took 0 ms or a start that waits for ever), and `id` begins. `dropped` lists them.
    Result skip_to(std::string_view id, std::string_view label, std::string_view detail, uint64_t now, Change* change,
                   std::vector<std::string>* dropped) {
        *change = Change::none;
        if (final()) return Result::over;
        const int at = index_of(id);
        const int from = steps_.empty() ? -1 : index_of(steps_.back().id);
        if (at < 0 || at <= from) return Result::refused;
        for (int i = at - 1; i > from; --i) {
            if (dropped) dropped->insert(dropped->begin(), plan_[static_cast<size_t>(i)]);
            plan_.erase(plan_.begin() + i);
        }
        return step(id, label, detail, 0, 0, now, change);
    }

    // The JSON of the file as it stands at `now` (a final state: as it stood when it ended, so that the steps' tookMs
    // add up to atMs).
    std::string render(uint64_t now) const {
        using nlohmann::json;
        json steps = json::array();
        for (const Step& s : steps_) {
            json o = {{"id", s.id}, {"label", s.label}};
            if (!s.detail.empty()) o["detail"] = s.detail;
            if (s.total) o["done"] = s.done, o["total"] = s.total;
            o["ms"] = s.ms;
            if (s.took >= 0) o["tookMs"] = s.took;
            if (!s.parts.empty()) {
                json parts = json::array();
                for (const Part& p : s.parts) parts.push_back({{"label", p.label}, {"tookMs", p.took}});
                o["parts"] = parts;
            }
            steps.push_back(std::move(o));
        }
        json doc = {
            {"format", 1},
            {"pid", who_.pid},
            {"kiln", who_.kiln},
            {"side", who_.side},
            {"started", who_.started},
            {"atMs", final() ? final_at_ : now},
            {"state", state_name(state_)},
            {"plan", plan_},
            {"steps", steps},
            {"why", (state_ == State::idle || state_ == State::failed) && !why_.empty() ? json(why_) : json(nullptr)},
        };
        if (world_started_) doc["worldMs"] = world_ms_;  // since 0.2.0-dev.29
        // invalid UTF-8 from a caller becomes U+FFFD instead of an exception
        return doc.dump(1, ' ', false, json::error_handler_t::replace) + "\n";
    }

private:
    void end_running(uint64_t now) {
        if (steps_.empty() || steps_.back().took >= 0) return;
        Step& s = steps_.back();
        s.took = static_cast<int64_t>(now >= s.ms ? now - s.ms : 0);
    }

    bool try_ready(uint64_t now) {
        if (!ready_due()) return false;
        end_running(now);
        state_ = State::ready;
        final_at_ = now;
        // kiln.log names the mark that never came: a player's report then shows it
        if (who_.side == "client" && !menu_)
            note_ = "progress.json: the start ended at the game's first world: the main menu's mark had not come (kiln-ui marks "
                    "the menu's first frame; a start straight into a world, or another mod's hook over the menu, ends it here)";
        return true;
    }

    Identity who_;
    std::vector<std::string> plan_;
    std::vector<Step> steps_;
    State state_ = State::booting;
    std::string why_;
    std::string note_;
    uint64_t final_at_ = 0;
    uint64_t world_ms_ = 0;  // the first world's mark, ms since started
    bool menu_ = false, server_started_ = false, world_started_ = false;
};

// The one writer. `sink` writes the whole text to the file (atomically) and says whether it could; `clock` is ms since
// `started`. threaded: a thread of its own does the writing (the game); otherwise pump() does it (a test).
class Writer {
public:
    using Sink = std::function<bool(const std::string&)>;
    using Clock = std::function<uint64_t()>;

    // on_note: a sentence for kiln.log (Model::take_note), told outside the writer's lock.
    Writer(Model model, Sink sink, Clock clock, bool threaded, std::function<void()> on_fail = {},
           std::function<void(const std::string&)> on_note = {})
        : model_(std::move(model)), sink_(std::move(sink)), clock_(std::move(clock)), on_fail_(std::move(on_fail)),
          on_note_(std::move(on_note)) {
        if (threaded) thread_ = std::thread([this] { loop(); });
    }
    // The game never destroys its writer (services/progress_file.cpp); a test does: the thread ends first.
    ~Writer() {
        {
            std::lock_guard lk(mu_);
            stop_ = true;
        }
        cv_.notify_all();
        if (thread_.joinable()) thread_.join();
    }
    Writer(const Writer&) = delete;
    Writer& operator=(const Writer&) = delete;

    Result step(std::string_view id, std::string_view label = {}, std::string_view detail = {}, uint64_t done = 0,
                uint64_t total = 0, bool claim_detail = false) {
        return apply([&](uint64_t now, Model::Change* c) {
            const std::string prev = model_.running();
            const Result r = model_.step(id, label, detail, done, total, now, c);
            if (r == Result::ok) {
                if (prev != id || total > 0 || !claim_detail) detail_claimed_ = false;
                if (claim_detail && !detail.empty()) detail_claimed_ = true;
            }
            // A slow living step (such as a post-update game-data decode moving within the same 1 %) repeats its
            // non-empty label/detail as a heartbeat: allow refreshing atMs/mtime at most once per kHeartbeatEveryMs so
            // the launcher's quiet check does not mistake live progress for a hang.
            if (r == Result::ok && *c == Model::Change::none && (!label.empty() || !detail.empty()) &&
                writes_ > 0 && now >= last_write_ && now - last_write_ >= kHeartbeatEveryMs) {
                *c = Model::Change::later;
            }
            return r;
        });
    }
    Result skip_to(std::string_view id, std::string_view label, std::string_view detail, std::vector<std::string>* dropped) {
        return apply([&](uint64_t now, Model::Change* c) {
            const Result r = model_.skip_to(id, label, detail, now, c, dropped);
            if (r == Result::ok) detail_claimed_ = false;
            return r;
        });
    }
    // The first step, which began before the writer existed (boot's start: at 0).
    Result first(std::string_view id, uint64_t at) {
        return apply([&](uint64_t, Model::Change* c) { return model_.step(id, {}, {}, 0, 0, at, c); });
    }
    // The detail of `id` when it is the running step; nothing otherwise (refused). Also refused once a v2 caller
    // claimed the step's canonical detail via api_step (so localized Win32 window lines never overwrite or race with
    // canonical English progress.json text).
    Result detail_if_running(std::string_view id, std::string_view detail) {
        return apply([&](uint64_t now, Model::Change* c) {
            const Model& m = model_;
            if (m.running() != id || detail_claimed_) return Result::refused;
            return model_.step(id, {}, detail, 0, 0, now, c);
        });
    }
    Result say(std::string_view label, std::string_view detail, std::pair<std::string, std::string>* was = nullptr) {
        return apply([&](uint64_t, Model::Change* c) { return model_.say(label, detail, was, c); });
    }
    // Waits until the file says what the model says, at most `ms`. Only for a caller that may not come back from its next call; needs the
    // writer's thread.
    bool settle(unsigned ms) {
        std::unique_lock lk(mu_);
        return cv_written_.wait_for(lk, std::chrono::milliseconds(ms), [this] { return written_final_ || (!pending_ && !writing_); });
    }
    Result part(std::string_view label, uint64_t took) {
        return apply([&](uint64_t, Model::Change* c) { return model_.part(label, took, c); });
    }
    Result loading() {
        return apply([&](uint64_t now, Model::Change* c) { return model_.loading(now, c); });
    }
    Result mark(Mark m) {
        return apply([&](uint64_t now, Model::Change* c) { return model_.mark(m, now, c); });
    }
    Result finish(State s, std::string_view why) {
        return apply([&](uint64_t now, Model::Change* c) { return model_.finish(s, why, now, c); });
    }

    // A test without the thread: writes what is due at the clock's time. Returns whether it wrote.
    bool pump() {
        std::unique_lock lk(mu_);
        return write_if_due(lk, clock_());
    }

    // Copies for a test.
    Model model() const {
        std::lock_guard lk(mu_);
        return model_;
    }
    uint64_t writes() const {
        std::lock_guard lk(mu_);
        return writes_;
    }
    uint64_t failures() const {
        std::lock_guard lk(mu_);
        return failures_;
    }
    bool done() const {
        std::lock_guard lk(mu_);
        return written_final_;
    }

private:
    template <class F>
    Result apply(F f) {
        std::string note;
        Result r = Result::over;
        {
            std::lock_guard lk(mu_);
            if (written_final_) return Result::over;
            Model::Change c = Model::Change::none;
            r = f(clock_(), &c);
            if (c == Model::Change::now) now_ = true, pending_ = true;
            else if (c == Model::Change::later) pending_ = true;
            if (c != Model::Change::none) cv_.notify_one();
            note = model_.take_note();
        }
        if (!note.empty() && on_note_) on_note_(note);
        return r;
    }

    // When the pending change may be written: at once for a step or state change, else 250 ms after the last write.
    uint64_t due_at() const { return now_ || writes_ == 0 ? 0 : last_write_ + kDetailEveryMs; }

    bool write_if_due(std::unique_lock<std::mutex>& lk, uint64_t now) {
        if (!pending_ || written_final_ || now < due_at()) return false;
        const std::string text = model_.render(now);
        const bool final = model_.final();
        pending_ = false;
        now_ = false;
        writing_ = true;
        // the disk is reached without the lock: a caller never waits for it (only this writer writes)
        lk.unlock();
        const bool ok = sink_ ? sink_(text) : false;
        lk.lock();
        writing_ = false;
        ++writes_;
        last_write_ = now;
        if (!ok && failures_++ == 0 && on_fail_) on_fail_();
        if (final) written_final_ = true;
        cv_written_.notify_all();
        return true;
    }

    void loop() {
        std::unique_lock lk(mu_);
        while (!written_final_ && !stop_) {
            if (!pending_) {
                cv_.wait(lk);
                continue;
            }
            const uint64_t now = clock_();
            const uint64_t due = due_at();
            if (now < due) {
                cv_.wait_for(lk, std::chrono::milliseconds(due - now));
                continue;
            }
            write_if_due(lk, now);
        }
    }

    mutable std::mutex mu_;
    std::condition_variable cv_, cv_written_;
    Model model_;
    Sink sink_;
    Clock clock_;
    std::function<void()> on_fail_;
    std::function<void(const std::string&)> on_note_;
    bool pending_ = false, now_ = false, writing_ = false, written_final_ = false, stop_ = false, detail_claimed_ = false;
    std::thread thread_;  // last: it starts once everything above is there
    uint64_t writes_ = 0, failures_ = 0, last_write_ = 0;
};

}  // namespace kiln::progress_file
