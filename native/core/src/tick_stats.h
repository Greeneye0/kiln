// SPDX-License-Identifier: MIT
// One kiln/logs/tick-stats.jsonl line (tick.cpp write_window: once a minute per world) and, since 0.2.0-dev.29 (issue #39:
// slow motion at each autosave that the old line could not attribute), the parts of the window it reports:
//   post_parts  the game's own wait for the world's jobs (WaitWorldJobs; server world only), the window services' end
//               (kiln.window_clock phase 4; server world only) and each Post subscriber by owner name;
//   pre_parts   the Pre subscribers, the 8 with the longest call;
//   worst       the window's worst step (Pre + step + Post) broken down the same way, with the local time it ended.
// Since dev.32.2, worst.slowHooks is optional, only for a step > 25 ms (kSlowStepMs; lowered from 50 ms so 25-49 ms
// hitches are captured) with measured handlers: the top five targets, [{hook, handlerMs, calls, mods:[{id, ms}]}].
// Since support-report-gaps, top-level hooks is optional on the primary world line: per-minute aggregate hook handler
// totals, {"totalMs":N,"calls":N,"top":[...]} (top 8 targets over the 60 s window), absent when no measured hooks ran.
// Both report time in hook handlers (mods' and Kiln's code), not the game's own function: structured/typed continuations
// and nested handlers are excluded. Raw hooks are not measured. Old keys and their formatting are unchanged. Normal steps
// only snapshot counters; names and sorting run only on a new slow worst step or once a minute.
// Since 0.2.0-dev.32.17, worst.hostSlow is optional, after slowHooks: {"name":"<handler>","ms":N}, the managed host's
// slowest handler in that step (a Kiln service tick handler, a queued event, a part of Kiln.Host's own step or
// "mod <id>"'s Pre) when it took at least 50 ms; the host names it through kiln.internal.tickstats.host
// (tickstats_internal.h). A fixed-size copy: the step allocates nothing for it.
// Since 0.2.0-dev.33.28, worst.gcMs is optional, after hostSlow: the process's .NET garbage collection pauses between the
// host's Pre and Post of that step, so a handler that was only interrupted is not taken for the cause. And the prediction
// world's line carries "rollbacks": its steps per second whose clock did not go forward (each replay has one), after total_ms.
// Each part is {max, total, over50}: its longest call, the sum over the window, and the calls longer than 50 ms. The fields
// before "subs" keep their names and meanings. The tick thread only adds numbers into slots sized when the subscriber lists
// change (Part::add, beat); owner names are looked up and the line is formatted when it is written, once a minute. Pure, so
// a host test drives it (tests/tick_stats_test.cpp).
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <string>
#include <utility>
#include <vector>

#include "tasks_stats.h"
#include "services/hooks_timing.h"

namespace kiln::tick::stats {

inline constexpr float kSlowMs = 50.0f;  // "over50"
inline constexpr size_t kPreTop = 8;     // Pre subscribers listed per line and in the worst step

// The game's world clock runs at 60 ticks a second (clock_rate 60.0 in every running minute, on a hosting client and on
// a dedicated server, whose steps advance it 2-3 ticks each).
inline constexpr double kClockTickMs = 1000.0 / 60.0;
inline constexpr double kPauseMinMs = 1000.0;
// A gap between two server-world steps that the world's clock did not cover: the world was paused (a single-player
// world stops while the game's menu is open, and its clock goes on from where it stopped), not stalled (after a stall
// the clock catches up in the next step: clock_rate stays 60 while rate drops). Such gaps go into "paused_ms", not
// "interval_ms" (since 0.2.0-dev.29.19; a player report read three menu pauses as 10-17 s stalls).
inline bool paused_gap(double gap_ms, uint32_t clock_delta) {
    return gap_ms >= kPauseMinMs && clock_delta * kClockTickMs < gap_ms * 0.5;
}
// The paused gaps of a window.
struct Paused {
    uint32_t count = 0;
    double total = 0;
    float max = 0;
    void add(float ms) {
        ++count;
        total += ms;
        if (ms > max) max = ms;
    }
};

// since 0.2.0-dev.29.19 (inbox 116): the world's impact memory pool (kiln.abilities' impact pool watch reads the same
// counters; docs/re/impact.md "The impact memory pool"), read once when the line is written: the allocator's bytes in
// use, their peak and its capacity, and the live impact instances with their peak. Shown only when sane (the watch's
// layout check: a capacity that is a power of two between 1 MiB and 1 GiB, used <= peak <= capacity, live <= peak).
struct ImpactPool {
    uint64_t used = 0, peak = 0, capacity = 0, live = 0, live_peak = 0;
};
inline bool impact_pool_sane(const ImpactPool& p) {
    return p.capacity >= (1ull << 20) && p.capacity <= (1ull << 30) && (p.capacity & (p.capacity - 1)) == 0 &&
           p.used <= p.peak && p.peak <= p.capacity && p.live <= p.live_peak && p.live_peak < (1ull << 24);
}

// One timed part over a window.
struct Part {
    float max = 0;
    double total = 0;
    uint32_t over = 0;  // calls longer than kSlowMs
    void add(float ms) {
        if (ms > max) max = ms;
        total += ms;
        if (ms > kSlowMs) ++over;
    }
    void merge(const Part& o) {
        if (o.max > max) max = o.max;
        total += o.total;
        over += o.over;
    }
    bool empty() const { return max == 0 && total == 0 && over == 0; }
};

// A subscriber's slot: parallel to one world's Pre or Post list, in run order. `cur` is its time in the current step.
struct Slot {
    uint64_t handle = 0, owner = 0;
    Part part;
    float cur = 0;
};

// The slots of one world's subscribers, and those of subscribers that left during the window (with what they took).
struct Subs {
    std::vector<Slot> pre, post, gone_pre, gone_post;
};

// Re-aligns `slots` with a new subscriber list (only when the list changed, not per step): a subscriber that stays keeps
// its window's numbers, one that left keeps them in `gone` until the line is written. SubPtr: anything with ->handle, ->owner.
template <class SubPtr>
void rebind(std::vector<Slot>& slots, std::vector<Slot>& gone, const std::vector<SubPtr>& subs) {
    std::vector<Slot> next(subs.size());
    for (size_t i = 0; i < subs.size(); ++i) {
        next[i].handle = subs[i]->handle;
        next[i].owner = subs[i]->owner;
        for (Slot& o : slots)
            if (o.handle != 0 && o.handle == next[i].handle) {
                next[i].part = o.part;
                o.handle = 0;  // taken
                break;
            }
    }
    for (const Slot& o : slots)
        if (o.handle != 0 && !o.part.empty()) gone.push_back(o);
    slots.swap(next);
}

// A new window: every slot starts again from zero.
inline void clear(Subs& s) {
    for (auto* v : {&s.pre, &s.post})
        for (Slot& x : *v) {
            x.part = Part{};
            x.cur = 0;
        }
    s.gone_pre.clear();
    s.gone_post.clear();
}

struct OwnerMs {
    uint64_t owner = 0;
    float ms = 0;
};

// What the managed host said of one step: its slowest handler (worst.hostSlow, since 0.2.0-dev.32.17; ms 0: none) and
// the step's garbage collection pause (worst.gcMs, since 0.2.0-dev.33.28; gc_ms 0: none). Fixed size, so keeping it
// allocates nothing.
inline constexpr size_t kHostSlowName = 64;  // with its terminating 0
struct HostSlow {
    float ms = 0;
    uint32_t len = 0;
    char name[kHostSlowName] = {};
    float gc_ms = 0;
};

// A pause told again (the Pre's end, then the Post's) only grows; a number that is not a positive time is ignored.
inline void note_gc(HostSlow& h, float ms) {
    if (ms > h.gc_ms && std::isfinite(ms)) h.gc_ms = ms;
}

// One prediction-world step's share of KilnPredictionState::prediction_ns: at most 1 ms, so a step the system interrupted
// does not hide what a usual one costs (0.05-0.5 ms).
inline uint64_t prediction_step_ns(double ms) {
    return ms > 0 ? static_cast<uint64_t>((ms < 1.0 ? ms : 1.0) * 1e6) : 0;
}

// The longest gap between two server-world steps in the last minute (kiln.internal.tickstats.host prediction_state):
// one slot per 5 s, written and read on that world's thread, no allocation.
struct RecentGap {
    static constexpr int kSlots = 12;
    static constexpr double kSlotMs = 5000.0;
    struct Slot {
        int64_t index = -1;
        float ms = 0;
        double at = 0;
    };
    Slot slot[kSlots];
    void add(float ms, double now) {
        const int64_t index = static_cast<int64_t>(now / kSlotMs);
        Slot& s = slot[index % kSlots];
        if (s.index != index) s = Slot{index, ms, now};
        else if (ms > s.ms) {
            s.ms = ms;
            s.at = now;
        }
    }
    // The longest gap of the last minute and how long ago it ended; 0, 0 when there is none.
    void get(double now, float* ms, float* age_ms) const {
        const int64_t index = static_cast<int64_t>(now / kSlotMs);
        *ms = 0;
        *age_ms = 0;
        for (const Slot& s : slot)
            if (s.index >= 0 && s.index > index - kSlots && s.ms > *ms) {
                *ms = s.ms;
                *age_ms = static_cast<float>(now - s.at);
            }
    }
};

// A handler of `ms` replaces a faster one (and only that). A name longer than kHostSlowName - 1 bytes is cut at a
// UTF-8 character boundary; a null name, or a time that is not a positive number, is ignored.
inline void note(HostSlow& h, const char* name, size_t len, float ms) {
    if (!name || !(ms > h.ms) || !std::isfinite(ms)) return;
    if (len >= kHostSlowName) {
        len = kHostSlowName - 1;
        while (len > 0 && (static_cast<unsigned char>(name[len]) & 0xC0) == 0x80) --len;
    }
    for (size_t i = 0; i < len; ++i) h.name[i] = name[i];
    h.name[len] = 0;
    h.len = static_cast<uint32_t>(len);
    h.ms = ms;
}

// The window's worst step: the one with the longest Pre + step + Post.
struct Worst {
    float total = -1;  // -1: no step yet
    float pre = 0, step = 0, post = 0, wait = 0, windows = 0;
    unsigned hour = 0, minute = 0, second = 0, milli = 0;
    std::vector<OwnerMs> pre_subs, post_subs;  // reserved for the lists (reserve): copying these allocates nothing
    std::vector<kiln::hooks::timing::SlowHook> slow_hooks;  // only a slow step resolves hook/mod strings
    HostSlow host_slow;  // since 0.2.0-dev.32.17: the managed host's slowest handler in that step
};

inline void reserve(Worst& w, const Subs& s) {
    w.pre_subs.reserve(s.pre.size());
    w.post_subs.reserve(s.post.size());
}

inline void reset(Worst& w) {
    w.total = -1;
    w.pre = w.step = w.post = w.wait = w.windows = 0;
    w.hour = w.minute = w.second = w.milli = 0;
    w.pre_subs.clear();  // keeps the capacity
    w.post_subs.clear();
    w.slow_hooks.clear();
    w.host_slow = HostSlow{};
}

// This step's times (ms) beat the window's worst: keeps them and every subscriber's time of this step. True when they did
// (the caller stamps the time). `post_ran`: the Post subscribers ran in this step (their `cur` is this step's).
inline bool beat(Worst& w, float pre, float step, float post, float wait, float windows, const Subs& s, bool post_ran) {
    const float total = pre + step + post;
    if (!(total > w.total)) return false;
    w.total = total;
    w.slow_hooks.clear();
    w.pre = pre;
    w.step = step;
    w.post = post;
    w.wait = wait;
    w.windows = windows;
    w.pre_subs.clear();
    for (const Slot& x : s.pre) w.pre_subs.push_back(OwnerMs{x.owner, x.cur});
    w.post_subs.clear();
    if (post_ran)
        for (const Slot& x : s.post) w.post_subs.push_back(OwnerMs{x.owner, x.cur});
    return true;
}

// ---- the line (written once a minute) ----

struct Pcts {
    float p50 = 0, p99 = 0, max = 0;
};
struct Named {
    std::string owner;
    Part part;
};
struct NamedMs {
    std::string owner;
    float ms = 0;
};

struct Line {
    unsigned year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;  // local time the line is written
    const char* world = nullptr;  // "server" | "prediction" | "client" on a game client; null on a dedicated server
    unsigned long long steps = 0;
    double rate = 0, clock_rate = 0;
    Pcts step, pre, post, interval;
    size_t pre_count = 0, post_count = 0;
    // since 0.2.0-dev.29
    bool waits = false;  // the server world with WaitWorldJobs: wait_ms, windows_ms and the worst step's wait/windows
    Pcts wait;           // over the steps that waited
    Part wait_part, windows;
    std::vector<Named> post_subs, pre_subs;  // pre_subs: the kPreTop with the longest call (top)
    bool has_worst = false;
    float worst_pre = 0, worst_step = 0, worst_post = 0, worst_wait = 0, worst_windows = 0;
    unsigned worst_hour = 0, worst_minute = 0, worst_second = 0, worst_milli = 0;
    std::vector<NamedMs> worst_post_subs, worst_pre_subs;  // worst_pre_subs: the kPreTop longest in that step
    std::vector<kiln::hooks::timing::SlowHook> slow_hooks;  // appended inside worst, absent when empty
    HostSlow worst_host_slow;  // since 0.2.0-dev.32.17: inside worst after slowHooks, absent when ms is 0
    // Issue #49: the kiln.tasks window, appended after every older field. Absent (has_tasks false)
    // when the task pool does not exist, so a line without a pool keeps its old shape byte for byte.
    bool has_tasks = false;
    kiln::tasks_stats::WindowSnapshot tasks;
    // since 0.2.0-dev.29.19, the server world's paused gaps (paused_gap), after every older field; absent when there
    // were none, so a line without a pause keeps its old shape
    Paused paused;
    // since 0.2.0-dev.29.19, the world's impact memory pool (ImpactPool), last; absent when unread or not sane
    bool has_impact = false;
    ImpactPool impact;
    // since 0.2.0-dev.32 (fix-step-perf), the inclusive step: t3 - t0, Pre + the game's step + Post (what a player waits for
    // the step), last; absent when not measured, so an older reader's line keeps its shape
    bool has_total = false;
    Pcts total;
    double total_mean = 0;
    // since 0.2.0-dev.33.28, the prediction world's rollbacks per second; absent on the other worlds' lines
    bool has_rollbacks = false;
    double rollbacks = 0;
    // Per-minute hook handler totals (totalMs, calls, top 8 targets) over the 60 s window; absent when empty so lines
    // without measured hook activity keep their older shape byte for byte.
    kiln::hooks::timing::WindowHooks window_hooks;
    // since 0.2.0-dev.32.9 (server-stall), the server world's sections from Kiln's own services (kiln.internal.tickstats,
    // tickstats_internal.h), last, in the order they were added: `,"<key>":<object>` each. Only those section_ok passes;
    // absent when none, so an older reader's line keeps its shape
    std::vector<std::pair<std::string, std::string>> sections;
};

// The keys the line has of its own: a section may not take one.
inline bool reserved_key(const std::string& k) {
    static const char* const kOwn[] = {"time",  "world",      "steps",     "rate",   "clock_rate", "step_ms",
                                       "pre_ms", "post_ms",   "interval_ms", "subs", "post_parts", "pre_parts",
                                       "worst", "tasks",      "paused_ms", "impact", "total_ms",   "hooks",  "rollbacks"};
    for (const char* o : kOwn)
        if (k == o) return true;
    return false;
}

// A section key: [a-z0-9_], 1 to 32 characters, none of the line's own.
inline bool section_key_ok(const std::string& k) {
    if (k.empty() || k.size() > 32 || reserved_key(k)) return false;
    for (char c : k)
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
    return true;
}

// A section's text is one JSON object on one line: it starts with '{', its braces and brackets balance outside strings
// and close only at its last character, strings end, and there is no control character. Not a full JSON parser: it keeps
// a service's mistake (or a cut-off buffer) from breaking the line, whose older fields a reader must still get.
inline bool section_json_ok(const std::string& s) {
    if (s.size() < 2 || s.front() != '{' || s.back() != '}') return false;
    std::vector<char> open;
    bool in_str = false, esc = false;
    for (size_t i = 0; i < s.size(); ++i) {
        const unsigned char c = static_cast<unsigned char>(s[i]);
        if (c < 0x20) return false;
        if (in_str) {
            if (esc) esc = false;
            else if (c == '\\') esc = true;
            else if (c == '"') in_str = false;
            continue;
        }
        if (c == '"') in_str = true;
        else if (c == '{' || c == '[') open.push_back(static_cast<char>(c));
        else if (c == '}' || c == ']') {
            if (open.empty() || open.back() != (c == '}' ? '{' : '[')) return false;
            open.pop_back();
            if (open.empty() && i + 1 != s.size()) return false;
        }
    }
    return !in_str && open.empty();
}

inline bool section_ok(const std::string& key, const std::string& json) { return section_key_ok(key) && section_json_ok(json); }

// Slots by owner name, in run order (an owner's first slot gives its place); one owner's subscribers add up.
template <class NameOf>
std::vector<Named> by_owner(const std::vector<Slot>& slots, const std::vector<Slot>& gone, NameOf&& name_of) {
    std::vector<Named> out;
    auto add = [&](const Slot& x) {
        std::string n = name_of(x.owner);
        for (Named& e : out)
            if (e.owner == n) {
                e.part.merge(x.part);
                return;
            }
        out.push_back(Named{std::move(n), x.part});
    };
    for (const Slot& x : slots) add(x);
    for (const Slot& x : gone) add(x);
    return out;
}

template <class NameOf>
std::vector<NamedMs> by_owner(const std::vector<OwnerMs>& v, NameOf&& name_of) {
    std::vector<NamedMs> out;
    for (const OwnerMs& x : v) {
        std::string n = name_of(x.owner);
        bool found = false;
        for (NamedMs& e : out)
            if (e.owner == n) {
                e.ms += x.ms;
                found = true;
                break;
            }
        if (!found) out.push_back(NamedMs{std::move(n), x.ms});
    }
    return out;
}

// The `n` with the longest call (or time), longest first; ties keep run order.
inline void top(std::vector<Named>& v, size_t n) {
    std::stable_sort(v.begin(), v.end(), [](const Named& a, const Named& b) { return a.part.max > b.part.max; });
    if (v.size() > n) v.resize(n);
}
inline void top(std::vector<NamedMs>& v, size_t n) {
    std::stable_sort(v.begin(), v.end(), [](const NamedMs& a, const NamedMs& b) { return a.ms > b.ms; });
    if (v.size() > n) v.resize(n);
}

namespace detail {

inline void appendf(std::string& out, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    va_list copy;
    va_copy(copy, ap);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) {
        va_end(copy);
        return;
    }
    if (static_cast<size_t>(n) < sizeof buf) {
        out.append(buf, static_cast<size_t>(n));
    } else {
        std::string big(static_cast<size_t>(n) + 1, '\0');
        std::vsnprintf(big.data(), big.size(), fmt, copy);
        big.resize(static_cast<size_t>(n));
        out += big;
    }
    va_end(copy);
}

inline double fin(double v) { return std::isfinite(v) ? v : 0.0; }

// A JSON string body: quotes, backslashes and control characters escaped; bytes that are not well-formed UTF-8 become '?'
// (a line a JSON reader rejects would hide its old fields too).
inline void escape(std::string& out, const std::string& s) {
    const auto* p = reinterpret_cast<const unsigned char*>(s.data());
    const size_t n = s.size();
    for (size_t i = 0; i < n;) {
        const unsigned char c = p[i];
        if (c == '"' || c == '\\') {
            out += '\\';
            out += static_cast<char>(c);
            ++i;
        } else if (c < 0x20) {
            appendf(out, "\\u%04x", static_cast<unsigned>(c));
            ++i;
        } else if (c < 0x80) {
            out += static_cast<char>(c);
            ++i;
        } else {
            const size_t len = c >= 0xF0 ? (c <= 0xF4 ? 4 : 0) : c >= 0xE0 ? 3 : c >= 0xC2 ? 2 : 0;
            bool ok = len != 0 && i + len <= n;
            for (size_t k = 1; ok && k < len; ++k) ok = (p[i + k] & 0xC0) == 0x80;
            if (ok && len == 3) {  // no overlong forms, no surrogates
                ok = !(c == 0xE0 && p[i + 1] < 0xA0) && !(c == 0xED && p[i + 1] >= 0xA0);
            } else if (ok && len == 4) {  // no overlong forms, nothing past U+10FFFF
                ok = !(c == 0xF0 && p[i + 1] < 0x90) && !(c == 0xF4 && p[i + 1] >= 0x90);
            }
            if (ok) {
                out.append(s, i, len);
                i += len;
            } else {
                out += '?';
                ++i;
            }
        }
    }
}

inline void part(std::string& out, const Part& p) {
    appendf(out, "\"max\":%.3f,\"total\":%.3f,\"over50\":%u", fin(p.max), fin(p.total), p.over);
}

inline void named_parts(std::string& out, const std::vector<Named>& v) {
    out += '[';
    for (size_t i = 0; i < v.size(); ++i) {
        out += i ? ",{\"owner\":\"" : "{\"owner\":\"";
        escape(out, v[i].owner);
        out += "\",";
        part(out, v[i].part);
        out += '}';
    }
    out += ']';
}

inline void named_ms(std::string& out, const std::vector<NamedMs>& v) {
    out += '[';
    for (size_t i = 0; i < v.size(); ++i) {
        out += i ? ",{\"owner\":\"" : "{\"owner\":\"";
        escape(out, v[i].owner);
        appendf(out, "\",\"ms\":%.3f}", fin(v[i].ms));
    }
    out += ']';
}

inline void hook_array(std::string& out, const std::vector<kiln::hooks::timing::SlowHook>& hooks) {
    out += '[';
    for (size_t i = 0; i < hooks.size(); ++i) {
        const auto& hook = hooks[i];
        out += i ? ",{\"hook\":\"" : "{\"hook\":\"";
        escape(out, hook.hook);
        appendf(out, "\",\"handlerMs\":%.3f,\"calls\":%llu,\"mods\":[", fin(hook.handler_ms),
                static_cast<unsigned long long>(hook.calls));
        for (size_t m = 0; m < hook.mods.size(); ++m) {
            out += m ? ",{\"id\":\"" : "{\"id\":\"";
            escape(out, hook.mods[m].id);
            appendf(out, "\",\"ms\":%.3f}", fin(hook.mods[m].ms));
        }
        out += "]}";
    }
    out += ']';
}

}  // namespace detail

// The whole line, newline included. Everything up to "subs" is byte for byte the line before 0.2.0-dev.29.
inline std::string format(const Line& l) {
    using detail::appendf;
    using detail::fin;
    std::string out;
    out.reserve(1024);
    char tag[48] = "";
    if (l.world) std::snprintf(tag, sizeof tag, "\"world\":\"%s\",", l.world);
    appendf(out,
            "{\"time\":\"%04u-%02u-%02uT%02u:%02u:%02u\",%s\"steps\":%llu,\"rate\":%.2f,\"clock_rate\":%.2f,"
            "\"step_ms\":{\"p50\":%.3f,\"p99\":%.3f,\"max\":%.3f},"
            "\"pre_ms\":{\"p50\":%.4f,\"p99\":%.4f,\"max\":%.3f},"
            "\"post_ms\":{\"p50\":%.4f,\"p99\":%.4f,\"max\":%.3f},"
            "\"interval_ms\":{\"p50\":%.2f,\"p99\":%.2f,\"max\":%.2f},\"subs\":{\"pre\":%zu,\"post\":%zu}",
            l.year, l.month, l.day, l.hour, l.minute, l.second, tag, l.steps, fin(l.rate), fin(l.clock_rate),
            fin(l.step.p50), fin(l.step.p99), fin(l.step.max), fin(l.pre.p50), fin(l.pre.p99), fin(l.pre.max),
            fin(l.post.p50), fin(l.post.p99), fin(l.post.max), fin(l.interval.p50), fin(l.interval.p99),
            fin(l.interval.max), l.pre_count, l.post_count);
    out += ",\"post_parts\":{";
    if (l.waits) {
        appendf(out, "\"wait_ms\":{\"p50\":%.4f,\"p99\":%.4f,", fin(l.wait.p50), fin(l.wait.p99));
        detail::part(out, l.wait_part);
        out += "},\"windows_ms\":{";
        detail::part(out, l.windows);
        out += "},";
    }
    out += "\"subs\":";
    detail::named_parts(out, l.post_subs);
    out += "},\"pre_parts\":{\"subs\":";
    detail::named_parts(out, l.pre_subs);
    out += '}';
    if (l.has_worst) {
        appendf(out, ",\"worst\":{\"at\":\"%02u:%02u:%02u.%03u\",\"pre\":%.3f,\"step\":%.3f,\"post\":%.3f", l.worst_hour,
                l.worst_minute, l.worst_second, l.worst_milli, fin(l.worst_pre), fin(l.worst_step), fin(l.worst_post));
        if (l.waits) appendf(out, ",\"wait\":%.3f,\"windows\":%.3f", fin(l.worst_wait), fin(l.worst_windows));
        out += ",\"post_subs\":";
        detail::named_ms(out, l.worst_post_subs);
        out += ",\"pre_subs\":";
        detail::named_ms(out, l.worst_pre_subs);
        if (!l.slow_hooks.empty()) {
            out += ",\"slowHooks\":";
            detail::hook_array(out, l.slow_hooks);
        }
        if (l.worst_host_slow.ms > 0) {
            out += ",\"hostSlow\":{\"name\":\"";
            detail::escape(out, std::string(l.worst_host_slow.name, std::min<size_t>(l.worst_host_slow.len, kHostSlowName - 1)));
            appendf(out, "\",\"ms\":%.3f}", fin(l.worst_host_slow.ms));
        }
        if (l.worst_host_slow.gc_ms > 0) appendf(out, ",\"gcMs\":%.3f", fin(l.worst_host_slow.gc_ms));
        out += '}';
    }
    if (l.has_tasks) {
        out += ',';
        out += kiln::tasks_stats::format_window_json(l.tasks);
    }
    if (l.paused.count)
        appendf(out, ",\"paused_ms\":{\"count\":%u,\"total\":%.1f,\"max\":%.1f}", l.paused.count, fin(l.paused.total),
                fin(l.paused.max));
    if (l.has_impact && impact_pool_sane(l.impact)) {
        const double cap = static_cast<double>(l.impact.capacity);
        appendf(out, ",\"impact\":{\"used_pct\":%.2f,\"peak_pct\":%.2f,\"capacity_mib\":%.0f,\"live\":%llu,\"live_peak\":%llu}",
                fin(static_cast<double>(l.impact.used) * 100.0 / cap), fin(static_cast<double>(l.impact.peak) * 100.0 / cap),
                fin(cap / (1024.0 * 1024.0)), static_cast<unsigned long long>(l.impact.live),
                static_cast<unsigned long long>(l.impact.live_peak));
    }
    if (l.has_total)
        appendf(out, ",\"total_ms\":{\"p50\":%.3f,\"p99\":%.3f,\"max\":%.3f,\"mean\":%.4f}", fin(l.total.p50), fin(l.total.p99),
                fin(l.total.max), fin(l.total_mean));
    if (l.has_rollbacks) appendf(out, ",\"rollbacks\":%.2f", fin(l.rollbacks));
    if (!l.window_hooks.empty()) {
        appendf(out, ",\"hooks\":{\"totalMs\":%.3f,\"calls\":%llu,\"top\":", fin(l.window_hooks.total_ms),
                static_cast<unsigned long long>(l.window_hooks.calls));
        detail::hook_array(out, l.window_hooks.top);
        out += '}';
    }
    for (const auto& [key, json] : l.sections) {
        if (!section_ok(key, json)) continue;
        out += ",\"";
        out += key;
        out += "\":";
        out += json;
    }
    out += "}\n";
    return out;
}

}  // namespace kiln::tick::stats
