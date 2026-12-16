// SPDX-License-Identifier: MIT
// tick-stats.jsonl's line and the parts of Pre and Post it reports since 0.2.0-dev.29 (src/tick_stats.h; issue #39): the old
// fields byte for byte, the job wait, the window services' end, the subscribers by owner name, the Pre top 8, the worst step,
// what a subscriber list change keeps, and that the step's bookkeeping allocates nothing. tick.cpp is checked as source
// (its hooks need the game). Prints the sample server line (crates/kiln-manage/src/logs.rs reads the same line).
#include <cstdio>
#include <cmath>
#include <cstring>
#include <limits>
#include <fstream>
#include <memory>
#include <sstream>
#include <string>
#include <vector>

#include "../src/tick_stats.h"

namespace {
int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL: %s\n", what);
    }
}
void check_eq(const std::string& got, const std::string& want, const char* what) {
    check(got == want, what);
    if (got != want) std::printf("  got:  %s\n  want: %s\n", got.c_str(), want.c_str());
}

using namespace kiln::tick::stats;

struct FakeSub {
    uint64_t handle, owner;
};
using FakePtr = std::shared_ptr<FakeSub>;
FakePtr sub(uint64_t handle, uint64_t owner) { return std::make_shared<FakeSub>(FakeSub{handle, owner}); }

std::string name_of(uint64_t owner) {
    switch (owner) {
    case 0: return "kiln";
    case 1: return "service:kiln-gameplay.dll";
    case 2: return "service:kiln-saves.dll";
    case 3: return "plugin:kiln-emf.dll";
    case 4: return "host:Kiln.Host";
    default: return "native:mod-" + std::to_string(owner);
    }
}

// The line as tick.cpp wrote it before 0.2.0-dev.29 (its format string, unchanged).
std::string old_line(const Line& l) {
    char tag[48] = "";
    if (l.world) std::snprintf(tag, sizeof tag, "\"world\":\"%s\",", l.world);
    char buf[1024];
    std::snprintf(buf, sizeof buf,
                  "{\"time\":\"%04u-%02u-%02uT%02u:%02u:%02u\",%s\"steps\":%llu,\"rate\":%.2f,\"clock_rate\":%.2f,"
                  "\"step_ms\":{\"p50\":%.3f,\"p99\":%.3f,\"max\":%.3f},"
                  "\"pre_ms\":{\"p50\":%.4f,\"p99\":%.4f,\"max\":%.3f},"
                  "\"post_ms\":{\"p50\":%.4f,\"p99\":%.4f,\"max\":%.3f},"
                  "\"interval_ms\":{\"p50\":%.2f,\"p99\":%.2f,\"max\":%.2f},\"subs\":{\"pre\":%zu,\"post\":%zu}}\n",
                  l.year, l.month, l.day, l.hour, l.minute, l.second, tag, l.steps, l.rate, l.clock_rate, l.step.p50,
                  l.step.p99, l.step.max, l.pre.p50, l.pre.p99, l.pre.max, l.post.p50, l.post.p99, l.post.max,
                  l.interval.p50, l.interval.p99, l.interval.max, l.pre_count, l.post_count);
    return buf;
}

Line base(const char* world) {
    Line l;
    l.year = 2026;
    l.month = 11;
    l.day = 15;
    l.hour = 13;
    l.minute = 25;
    l.second = 9;
    l.world = world;
    l.steps = 2621;
    l.rate = 43.68;
    l.clock_rate = 60.02;
    l.step = {9.812f, 11.004f, 11.0f};
    l.pre = {0.9375f, 9.625f, 127.25f};
    l.post = {0.3125f, 0.84375f, 10249.5f};
    l.interval = {16.75f, 21.5f, 10271.25f};
    l.pre_count = 30;
    l.post_count = 5;
    return l;
}
}  // namespace

int main(int argc, char** argv) {
    // ---- a part ----
    Part p;
    p.add(10);
    p.add(50);     // not over 50
    p.add(50.5f);  // over
    p.add(6034);
    check(p.max == 6034 && p.over == 2 && p.total == 6144.5, "a part: its longest call, the sum, the calls over 50 ms");

    // ---- the slots follow the subscriber lists ----
    Subs s;
    std::vector<FakePtr> pre = {sub(11, 1), sub(12, 2), sub(13, 3)};
    std::vector<FakePtr> post = {sub(21, 1), sub(22, 0), sub(23, 2), sub(24, 3)};
    rebind(s.pre, s.gone_pre, pre);
    rebind(s.post, s.gone_post, post);
    check(s.pre.size() == 3 && s.post.size() == 4 && s.post[2].handle == 23 && s.post[2].owner == 2,
          "slots line up with the lists, in run order");
    s.post[2].part.add(7000);  // kiln.saves' Post took 7 s
    s.pre[0].part.add(3);
    std::vector<FakePtr> post2 = {sub(21, 1), sub(23, 2), sub(25, 4)};  // kiln.saves stays, one goes, the host joins
    rebind(s.post, s.gone_post, post2);
    check(s.post.size() == 3 && s.post[1].handle == 23 && s.post[1].part.max == 7000 && s.post[2].part.empty(),
          "a subscriber that stays keeps its window's numbers; a new one starts at zero");
    check(s.gone_post.empty(), "one that left without a call this window is not kept");
    s.post[2].part.add(1);
    std::vector<FakePtr> post3 = {sub(21, 1), sub(23, 2)};
    rebind(s.post, s.gone_post, post3);
    check(s.gone_post.size() == 1 && s.gone_post[0].owner == 4 && s.gone_post[0].part.total == 1,
          "one that left keeps its numbers in gone until the line is written");

    // ---- the worst step: no allocation per step ----
    {
        Worst w;
        reserve(w, s);
        const auto* pre_data = w.pre_subs.data();
        const auto* post_data = w.post_subs.data();
        s.pre[0].cur = 1.5f;
        s.pre[1].cur = 0.25f;
        s.pre[2].cur = 4.0f;
        s.post[0].cur = 0.125f;
        s.post[1].cur = 6400.0f;
        check(beat(w, 6.0f, 9.0f, 6402.0f, 1.5f, 0.0625f, s, true), "the first step is the worst so far");
        check(!beat(w, 6.0f, 9.0f, 100.0f, 0, 0, s, true), "a shorter step does not replace it");
        check(w.post == 6402.0f && w.wait == 1.5f && w.post_subs.size() == 2 && w.post_subs[1].owner == 2 &&
                  w.post_subs[1].ms == 6400.0f && w.pre_subs.size() == 3 && w.pre_subs[2].ms == 4.0f,
              "the worst step keeps its parts and each subscriber's time");
        check(w.pre_subs.data() == pre_data && w.post_subs.data() == post_data, "copying a worst step allocates nothing");
        check(beat(w, 9000.0f, 9.0f, 0.5f, 0, 0, s, false) && w.post_subs.empty() && w.pre_subs.size() == 3,
              "a worst step without Post keeps no Post subscriber times");
        reset(w);
        check(w.total < 0 && w.pre_subs.empty() && w.pre_subs.capacity() >= 3, "a new window keeps the capacity");
    }

    // ---- the old fields, byte for byte ----
    {
        const Line l = base(nullptr);
        std::string got = format(l), want = old_line(l);
        const std::string head = want.substr(0, want.size() - 2);  // up to "subs":{...} without the closing "}\n"
        check(got.compare(0, head.size(), head) == 0 && got.size() > head.size() && got[head.size()] == ',',
              "a dedicated server's line starts with the old line, field for field; new fields follow \"subs\"");
        const Line c = base("client");
        got = format(c);
        want = old_line(c);
        check(got.compare(0, want.size() - 2, want, 0, want.size() - 2) == 0, "a client world's line too (\"world\" tag)");
        check(got.find("\"wait_ms\"") == std::string::npos && got.find("\"windows_ms\"") == std::string::npos,
              "a client-side world does not wait for jobs: no wait_ms, no windows_ms");
        check(got.back() == '\n' && got.find('\n') == got.size() - 1, "one line, newline-terminated");
    }

    // ---- a server line with its parts (the player's case: a 10 s stall in kiln.saves' Post) ----
    {
        Line l = base(nullptr);
        l.waits = true;
        l.wait = {0.25f, 0.6875f, 1.5f};
        l.wait_part.add(0.25f);
        l.wait_part.add(1.5f);
        l.windows.add(0.0625f);
        Subs t;
        std::vector<FakePtr> tpre, tpost = {sub(1, 1), sub(2, 0), sub(3, 2), sub(4, 3), sub(5, 0)};
        for (uint64_t i = 0; i < 10; ++i) tpre.push_back(sub(100 + i, 10 + i));
        rebind(t.pre, t.gone_pre, tpre);
        rebind(t.post, t.gone_post, tpost);
        for (size_t i = 0; i < t.pre.size(); ++i) t.pre[i].part.add(static_cast<float>(i));  // 0..9 ms
        t.post[0].part.add(0.5f);
        t.post[1].part.add(0.25f);
        t.post[2].part.add(10240.0f);
        t.post[3].part.add(4.0f);
        t.post[4].part.add(60.0f);  // a second subscriber of "kiln": merged with the first
        l.post_subs = by_owner(t.post, t.gone_post, name_of);
        l.pre_subs = by_owner(t.pre, t.gone_pre, name_of);
        top(l.pre_subs, kPreTop);
        check(l.post_subs.size() == 4 && l.post_subs[1].owner == "kiln" && l.post_subs[1].part.max == 60.0f &&
                  l.post_subs[1].part.total == 60.25 && l.post_subs[1].part.over == 1,
              "one owner's subscribers add up into one entry, at its first place");
        check(l.pre_subs.size() == 8 && l.pre_subs[0].owner == "native:mod-19" && l.pre_subs[7].owner == "native:mod-12",
              "Pre: the 8 with the longest call, longest first");
        l.has_worst = true;
        l.worst_hour = 13;
        l.worst_minute = 24;
        l.worst_second = 58;
        l.worst_milli = 512;
        l.worst_pre = 6.0f;
        l.worst_step = 9.5f;
        l.worst_post = 10249.5f;
        l.worst_wait = 1.5f;
        l.worst_windows = 0.0625f;
        l.worst_post_subs = by_owner(std::vector<OwnerMs>{{1, 0.5f}, {0, 0.25f}, {2, 10240.0f}, {3, 4.0f}, {0, 1.0f}}, name_of);
        l.worst_pre_subs = by_owner(std::vector<OwnerMs>{{10, 1.0f}, {11, 5.0f}}, name_of);
        top(l.worst_pre_subs, kPreTop);
        const std::string got = format(l);
        const std::string tail =
            ",\"post_parts\":{\"wait_ms\":{\"p50\":0.2500,\"p99\":0.6875,\"max\":1.500,\"total\":1.750,\"over50\":0},"
            "\"windows_ms\":{\"max\":0.062,\"total\":0.062,\"over50\":0},"
            "\"subs\":[{\"owner\":\"service:kiln-gameplay.dll\",\"max\":0.500,\"total\":0.500,\"over50\":0},"
            "{\"owner\":\"kiln\",\"max\":60.000,\"total\":60.250,\"over50\":1},"
            "{\"owner\":\"service:kiln-saves.dll\",\"max\":10240.000,\"total\":10240.000,\"over50\":1},"
            "{\"owner\":\"plugin:kiln-emf.dll\",\"max\":4.000,\"total\":4.000,\"over50\":0}]},"
            "\"pre_parts\":{\"subs\":[{\"owner\":\"native:mod-19\",\"max\":9.000,\"total\":9.000,\"over50\":0},"
            "{\"owner\":\"native:mod-18\",\"max\":8.000,\"total\":8.000,\"over50\":0},"
            "{\"owner\":\"native:mod-17\",\"max\":7.000,\"total\":7.000,\"over50\":0},"
            "{\"owner\":\"native:mod-16\",\"max\":6.000,\"total\":6.000,\"over50\":0},"
            "{\"owner\":\"native:mod-15\",\"max\":5.000,\"total\":5.000,\"over50\":0},"
            "{\"owner\":\"native:mod-14\",\"max\":4.000,\"total\":4.000,\"over50\":0},"
            "{\"owner\":\"native:mod-13\",\"max\":3.000,\"total\":3.000,\"over50\":0},"
            "{\"owner\":\"native:mod-12\",\"max\":2.000,\"total\":2.000,\"over50\":0}]},"
            "\"worst\":{\"at\":\"13:24:58.512\",\"pre\":6.000,\"step\":9.500,\"post\":10249.500,\"wait\":1.500,"
            "\"windows\":0.062,\"post_subs\":[{\"owner\":\"service:kiln-gameplay.dll\",\"ms\":0.500},"
            "{\"owner\":\"kiln\",\"ms\":1.250},{\"owner\":\"service:kiln-saves.dll\",\"ms\":10240.000},"
            "{\"owner\":\"plugin:kiln-emf.dll\",\"ms\":4.000}],"
            "\"pre_subs\":[{\"owner\":\"native:mod-11\",\"ms\":5.000},{\"owner\":\"native:mod-10\",\"ms\":1.000}]}}\n";
        const std::string want_head = old_line(l);
        check_eq(got, want_head.substr(0, want_head.size() - 2) + tail, "the server line with its parts, exactly");
        std::printf("sample: %s", got.c_str());
    }

    // ---- owner names are JSON strings whatever they hold ----
    {
        std::string out;
        detail::escape(out, std::string("mod:\"q\"\\x\x01\t") + "\xC3\xA9" + "\xE2\x82\xAC" + "\xF0\x9F\x94\xA5" + "\xFF" +
                                "\xC3" + "\xED\xA0\x80" + "\xC0\xAF" + "end");
        check_eq(out, std::string("mod:\\\"q\\\"\\\\x\\u0001\\u0009") + "\xC3\xA9" + "\xE2\x82\xAC" + "\xF0\x9F\x94\xA5" +
                          "??" + "???" + "??" + "end",
                 "quotes, backslashes and control characters escaped; well-formed UTF-8 kept, other bytes '?'");
    }

    // ---- paused gaps (0.2.0-dev.29.19): the world's clock stood still, so it is a pause, not a stall ----
    {
        // a player's report: 17.4 s, 9.9 s and 16.6 s in the game's menu, the clock going on by a tick or so after each
        check(paused_gap(17440.0, 1) && paused_gap(9902.0, 13) && paused_gap(16662.0, 2), "menu pauses: the clock did not cover them");
        // a 10 s save stall, then the clock catching up in one step (clock_rate 60.02 while rate fell to 43.68)
        check(!paused_gap(10271.25, 616), "a stall the clock caught up is not a pause");
        // a dedicated server's step is 2-3 ticks: its slow steps are not pauses
        check(!paused_gap(50.0, 3) && !paused_gap(683.0, 1) && !paused_gap(1200.0, 70), "short gaps and caught-up gaps are not pauses");
        Line l = base(nullptr);
        const std::string plain = format(l);
        check(plain.find("paused_ms") == std::string::npos, "no pause: no paused_ms, the old line unchanged");
        l.paused.add(17440.0f);
        l.paused.add(9902.0f);
        const std::string got = format(l);
        check(got.size() > 2 && got.compare(0, plain.size() - 2, plain, 0, plain.size() - 2) == 0, "paused_ms comes after every older field");
        check(got.find(",\"paused_ms\":{\"count\":2,\"total\":27342.0,\"max\":17440.0}}\n") != std::string::npos, "paused_ms: count, total, max");
    }

    // ---- the impact memory pool (0.2.0-dev.29.19, inbox 116): last, only when read and sane ----
    {
        Line l = base(nullptr);
        l.paused.add(17440.0f);
        const std::string plain = format(l);
        check(plain.find("\"impact\"") == std::string::npos, "no reading: no impact object, the old line unchanged");
        l.impact = ImpactPool{4ull << 20, 8ull << 20, 16ull << 20, 120, 300};
        check(format(l) == plain, "a reading not flagged: no impact object");
        l.has_impact = true;
        const std::string got = format(l);
        check(got.size() > 2 && got.compare(0, plain.size() - 2, plain, 0, plain.size() - 2) == 0, "impact comes after every older field");
        check(got.find(",\"impact\":{\"used_pct\":25.00,\"peak_pct\":50.00,\"capacity_mib\":16,\"live\":120,\"live_peak\":300}}\n") !=
                  std::string::npos,
              "impact: used and peak percent of capacity, capacity, live and peak instances");
        check(impact_pool_sane(l.impact), "a 16 MiB pool is sane");
        ImpactPool bad = l.impact;
        bad.capacity = (16ull << 20) + 8;
        check(!impact_pool_sane(bad), "a capacity that is no power of two is not sane");
        bad = l.impact;
        bad.used = bad.peak + 1;
        check(!impact_pool_sane(bad), "used above its peak is not sane");
        bad = l.impact;
        bad.live = bad.live_peak + 1;
        check(!impact_pool_sane(bad), "live above its peak is not sane");
        bad = l.impact;
        bad.capacity = 512 * 1024;
        bad.used = bad.peak = 0;
        check(!impact_pool_sane(bad), "under 1 MiB is not sane");
        l.impact = bad;
        check(format(l) == plain, "a reading that is not sane is left out");
    }

    // ---- the inclusive step (fix-step-perf, dev.32): t3 - t0, Pre + the game's step + Post, after every older field ----
    {
        Line l = base(nullptr);
        l.has_impact = true;
        l.impact = ImpactPool{4ull << 20, 8ull << 20, 16ull << 20, 120, 300};
        const std::string plain = format(l);
        check(plain.find("\"total_ms\"") == std::string::npos, "no inclusive times: no total_ms, the old line unchanged");
        l.has_total = true;
        l.total = {2.5, 9.25, 31.0};
        l.total_mean = 2.875;
        const std::string got = format(l);
        check(got.size() > 2 && got.compare(0, plain.size() - 2, plain, 0, plain.size() - 2) == 0, "total_ms comes after every older field");
        check(got.find(",\"total_ms\":{\"p50\":2.500,\"p99\":9.250,\"max\":31.000,\"mean\":2.8750}}\n") != std::string::npos,
              "total_ms: the inclusive step's p50, p99, max and mean");
    }

    // ---- sections of Kiln's services (kiln.internal.tickstats, server-stall dev.32.9): last, only well-formed ones ----
    {
        Line l = base(nullptr);
        l.has_total = true;
        l.total = {2.5, 9.25, 31.0};
        l.total_mean = 2.875;
        const std::string plain = format(l);
        check(plain.find("\"net\"") == std::string::npos, "no section: the old line unchanged");
        l.sections.push_back({"net", "{\"pool\":{\"used\":20,\"cap\":2048},\"game\":{\"ack_full\":0}}"});
        const std::string got = format(l);
        check(got.size() > 2 && got.compare(0, plain.size() - 2, plain, 0, plain.size() - 2) == 0,
              "a section comes after every older field, total_ms included");
        check(got.find(",\"net\":{\"pool\":{\"used\":20,\"cap\":2048},\"game\":{\"ack_full\":0}}}\n") != std::string::npos,
              "the section as its service wrote it, then the line's end");
        Line bad = base(nullptr);
        bad.sections = {{"net", "{\"a\":1"},          // cut off
                        {"impact", "{\"a\":1}"},      // a key the line has of its own
                        {"Net", "{\"a\":1}"},         // not [a-z0-9_]
                        {"x", "{\"a\":1}{\"b\":2}"}, // two objects
                        {"y", "{\"a\":\"line\nbreak\"}"}, // a control character
                        {"z", "[1,2]"},                 // no object
                        {"s", "{\"a\":\"}\"}"}};      // a brace inside a string is text: this one is fine
        const std::string b = format(bad);
        check(b.find("\"net\"") == std::string::npos && b.find("\"Net\"") == std::string::npos && b.find("\"x\"") == std::string::npos &&
                  b.find("\"y\"") == std::string::npos && b.find("\"z\"") == std::string::npos &&
                  b.find(",\"impact\":{\"a\"") == std::string::npos,
              "a broken section is left out, the line keeps its older fields");
        check(b.find(",\"s\":{\"a\":\"}\"}}\n") != std::string::npos, "a brace inside a string does not close the object");
        check(section_key_ok("net") && section_key_ok("a_1") && !section_key_ok("") && !section_key_ok("total_ms") &&
                  !section_key_ok("hooks") && !section_key_ok(std::string(33, 'a')) && !section_key_ok("a-b"),
              "section keys: [a-z0-9_], 1 to 32, none of the line's own");
    }

    // ---- worst.hostSlow (0.2.0-dev.32.17, freeze-fixes): the managed host's slowest handler in the worst step ----
    {
        HostSlow h;
        note(h, "kiln config", 11, 60.0f);
        note(h, "mod kiln-auto-loot", 18, 55.0f);  // faster: does not replace it
        check(h.ms == 60.0f && std::string(h.name, h.len) == "kiln config", "a note keeps the slowest handler of the step");
        note(h, "kiln queued event HudScreenOpened", 33, 2339.5f);
        check(h.ms == 2339.5f && std::string(h.name, h.len) == "kiln queued event HudScreenOpened" && h.name[h.len] == 0,
              "a slower one replaces it, its name copied");
        note(h, nullptr, 4, 9000.0f);
        note(h, "nan", 3, std::nanf(""));
        note(h, "inf", 3, std::numeric_limits<float>::infinity());
        check(h.ms == 2339.5f, "a null name or a time that is not a number changes nothing");
        HostSlow cut;
        std::string longname(62, 'a');
        longname += "\xc3\xa9tape";  // a two-byte character across the 63-byte limit
        note(cut, longname.data(), longname.size(), 70.0f);
        check(cut.len == 62 && cut.name[62] == 0, "a long name is cut to 63 bytes, at a character boundary");
        std::string exact(70, 'b');
        HostSlow cut2;
        note(cut2, exact.data(), exact.size(), 70.0f);
        check(cut2.len == kHostSlowName - 1 && cut2.name[kHostSlowName - 1] == 0, "an ASCII name keeps 63 bytes");

        Worst w;
        w.host_slow = h;
        reset(w);
        check(w.host_slow.ms == 0 && w.host_slow.len == 0, "a new window forgets the worst step's slow handler");

        Line l = base(nullptr);
        l.has_worst = true;
        l.worst_pre = 2340.0f;
        const std::string plain = format(l);
        check(plain.find("hostSlow") == std::string::npos, "no slow handler named: no hostSlow, the old worst unchanged");
        l.worst_host_slow = h;
        const std::string got = format(l);
        const std::string hs = ",\"hostSlow\":{\"name\":\"kiln queued event HudScreenOpened\",\"ms\":2339.500}";
        const std::string want = ",\"pre_subs\":[]" + hs + "}";
        check(got.find(want) != std::string::npos, "hostSlow: the name and ms, last inside worst");
        if (got.find(want) == std::string::npos) std::printf("  got: %s", got.c_str());
        std::string without = got;
        if (const size_t at = without.find(hs); at != std::string::npos) without.erase(at, hs.size());
        check(without == plain, "with hostSlow removed the line is the old one, byte for byte");
        Line q = base(nullptr);
        q.has_worst = true;
        note(q.worst_host_slow, "say \"hi\"\\", 9, 51.0f);
        check(format(q).find("\"hostSlow\":{\"name\":\"say \\\"hi\\\"\\\\\",\"ms\":51.000}") != std::string::npos,
              "the name is escaped as JSON");
    }

    // ---- the tasks section (issue #49): appended last, absent without a pool ----
    {
        Line l = base(nullptr);
        check(format(l).find("\"tasks\"") == std::string::npos, "no pool: no tasks object, the old line unchanged");
        l.has_tasks = true;
        l.tasks.id = 7;
        l.tasks.span_ns = 60'000'000'000ull;
        l.tasks.pool.workers = 3;
        l.tasks.pool.long_running = 1;
        l.tasks.pool.queue_max = 12;
        l.tasks.owner_count = 1;
        auto& o = l.tasks.owners[0];
        o.present = true;
        std::strcpy(o.owner_name, "kiln-auto-loot");
        o.queued_max = 4;
        o.running_current = 1;
        o.running_max = 2;
        o.completed = 120;
        o.cancelled = 2;
        o.cpu_ns = 830'500'000ull;
        o.wall_ns = 910'200'000ull;
        o.longest_ns = 44'100'000ull;
        std::strcpy(o.longest_name, "loot-scan");
        l.tasks.apply.applied = 96;
        l.tasks.apply.deferred = 3;
        l.tasks.apply.apply_ns = 4'200'000ull;
        l.tasks.apply.owner_budget_stops = 1;
        l.tasks.apply.owners_served = 1;
        const std::string got = format(l);
        const std::string want_tasks =
            ",\"tasks\":{\"window\":{\"id\":7,\"span_ms\":60000.000,\"age_ms\":0.000},"
            "\"pool\":{\"workers\":3,\"long_running\":1,\"queue_max\":12},"
            "\"owners\":[{\"owner\":\"kiln-auto-loot\",\"queued\":{\"current\":0,\"max\":4},"
            "\"running\":{\"current\":1,\"max\":2},\"completed\":120,\"faulted\":0,\"cancelled\":2,"
            "\"cpu_ms\":830.500,\"wall_ms\":910.200,\"longest_ms\":44.100,\"longest_name\":\"loot-scan\","
            "\"queued_too_long\":0,\"running_too_long\":0,\"queue_full\":0,\"unload_blocked\":0}],"
            "\"apply\":{\"applied\":96,\"deferred\":3,\"cancelled\":0,\"ms\":4.200,\"owner_budget_stops\":1,"
            "\"step_budget_stops\":0,\"owners_served\":1,\"backlog\":0},\"hops\":{\"refused\":0}}}\n";
        check(got.size() > want_tasks.size() && got.compare(got.size() - want_tasks.size(), want_tasks.size(), want_tasks) == 0,
              "with a pool: the tasks object is appended after the existing fields, exactly");
        if (got.size() <= want_tasks.size() || got.compare(got.size() - want_tasks.size(), want_tasks.size(), want_tasks) != 0)
            std::printf("  got tail: %s", got.c_str());

        // #82: a hosting client's client-world line carries only that world's hop account (the window is on its
        // server line), so the pool-wide parts never appear twice
        Line c = base("client");
        c.has_tasks = true;
        c.tasks.apply_only = true;
        c.tasks.apply.applied = 7;
        c.tasks.apply.deferred = 2;
        c.tasks.apply.apply_ns = 500'000ull;
        c.tasks.apply.owner_budget_stops = 1;
        c.tasks.apply.owners_served = 1;
        c.tasks.apply.backlog = 2;
        c.tasks.hops_refused = 3;
        const std::string client = format(c);
        const std::string want_client =
            ",\"tasks\":{\"apply\":{\"applied\":7,\"deferred\":2,\"cancelled\":0,\"ms\":0.500,\"owner_budget_stops\":1,"
            "\"step_budget_stops\":0,\"owners_served\":1,\"backlog\":2},\"hops\":{\"refused\":3}}}\n";
        check(client.size() > want_client.size() &&
                  client.compare(client.size() - want_client.size(), want_client.size(), want_client) == 0 &&
                  client.find("\"window\"") == std::string::npos && client.find("\"owners\"") == std::string::npos,
              "a client world's apply-only tasks object: its apply and hops only, exactly");
        if (client.size() <= want_client.size() || client.compare(client.size() - want_client.size(), want_client.size(), want_client) != 0)
            std::printf("  got tail: %s", client.c_str());
    }

    // ---- no number that is not a number ----
    {
        Line l = base(nullptr);
        l.rate = std::nan("");
        l.post.max = std::numeric_limits<float>::infinity();
        const std::string got = format(l);
        check(got.find("nan") == std::string::npos && got.find("inf") == std::string::npos, "non-finite numbers are 0");
    }

    // ---- tick.cpp uses it as described ----
    if (argc < 2) {
        std::printf("usage: tick_stats_test <tick.cpp>\n");
        return 2;
    }
    std::ifstream in(argv[1]);
    std::stringstream ss;
    ss << in.rdbuf();
    const std::string src = ss.str();
    auto body = [&](const char* head) {
        const size_t fn = src.find(head);
        const size_t end = fn == std::string::npos ? fn : src.find("\n}\n", fn);
        return fn == std::string::npos || end == std::string::npos ? std::string() : src.substr(fn, end - fn);
    };
    const std::string server = body("uintptr_t server_step(");
    const std::string other = body("uintptr_t other_step(");
    check(server.find("run(g_pre, g_slots.pre, info, now_ms());") != std::string::npos &&
              server.find("run_post(g_post, g_slots.post, info, te);") != std::string::npos,
          "the server world times each Pre and Post subscriber");
    const size_t wait = server.find("g_wait_jobs(storage");
    const size_t tw = server.find("const double tw = now_ms();");
    const size_t end = server.find("window_clock::end();");
    const size_t te = server.find("const double te = now_ms();");
    check(wait != std::string::npos && wait < tw && tw < end && end < te,
          "the server world times the job wait and the window services' end apart");
    check(other.find("run_subs(K.pre, K.slots.pre, info, now_ms());") != std::string::npos &&
              other.find("run_subs(K.post, K.slots.post, info, t2);") != std::string::npos,
          "the client-side worlds time each subscriber");
    check(!server.empty() && server.find("owner_name") == std::string::npos, "no owner name is looked up on a server step");
    const std::string line = body("void write_line(");
    check(line.find("reg::owner_name(owner)") != std::string::npos && line.find("stats::format(l)") != std::string::npos,
          "owner names are looked up and the line formatted when it is written");
    check(src.find("interval_ms") == std::string::npos, "tick.cpp has no line format of its own any more");
    check(server.find("stats::paused_gap(gap, info.clock_delta)") != std::string::npos && server.find("g_win.paused.add(gap)") != std::string::npos,
          "the server world keeps its paused gaps out of interval_ms");
    check(line.find("l.has_impact = read_impact_pool(kind, &l.impact);") != std::string::npos,
          "each world's line reads its impact pool when it is written (once a minute, not on a step)");
    const std::string pool = body("bool read_impact_pool(");
    check(pool.find("KILN_WORLD_PREDICTION") != std::string::npos && pool.find("guard::copy") != std::string::npos &&
              pool.find("impact_control_off()") != std::string::npos &&
              pool.find("_wfopen") == std::string::npos && pool.find("filesystem::exists") == std::string::npos &&
              pool.find("stats::impact_pool_sane") != std::string::npos && pool.find("new ") == std::string::npos,
          "the pool read: no prediction world, guarded reads, off-tick control flag (no sync file I/O), sane only, no allocation");
    check(src.find("ImpactControlWatcher") != std::string::npos && src.find("L\"impacts\"") != std::string::npos &&
              body("void shutdown()").find("g_impact_ctl") != std::string::npos,
          "tick.cpp watches kiln/control/impacts off-tick and stops it in tick::shutdown()");

    check(line.find("if (kind == KILN_WORLD_SERVER) collect_sections(l.sections);") != std::string::npos,
          "the services' sections go on the server world's line only, when it is written");
    const std::string coll = body("void collect_sections(");
    check(coll.find("std::lock_guard calls(g_section_calls);") != std::string::npos && coll.find("reg::owner_alive") != std::string::npos &&
              coll.find("catch (...)") != std::string::npos && coll.find("n > buf.size()") != std::string::npos,
          "sections run under the call lock remove waits on, skip a gone owner, a throw and an overlong text");
    // worst.hostSlow (0.2.0-dev.32.17): each world's step starts its own note and reads it when it ends
    check(server.find("const HostSlowScope host_slow;") != std::string::npos &&
              other.find("const HostSlowScope host_slow;") != std::string::npos,
          "each world's step starts with no slow handler named (and gives an outer step's back)");
    check(body("void account_worst(").find("w.worst.host_slow = t_host_slow;") != std::string::npos &&
              line.find("l.worst_host_slow = w.worst.host_slow;") != std::string::npos,
          "the worst step keeps the host's slowest handler and the line says it");
    check(src.find("void KILN_CALL tickstats_note_slow(const char* name, size_t len, float ms) { stats::note(t_host_slow, name, len, ms); }") !=
              std::string::npos,
          "the host's note only copies into this thread's step (no lock, no allocation)");
    const std::string rem = body("KilnResult KILN_CALL tickstats_remove(");
    check(rem.find("std::lock_guard calls(g_section_calls);") != std::string::npos, "remove_section waits for a running line");

    std::printf("%d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
