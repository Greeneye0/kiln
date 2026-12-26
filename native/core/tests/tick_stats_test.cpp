// SPDX-License-Identifier: MIT
// tick-stats.jsonl's line and the parts of Pre and Post it reports since 0.2.0-dev.29 (src/tick_stats.h; issue #39): the old
// fields byte for byte, the job wait, the window services' end, the subscribers by owner name, the Pre top 8, the worst step,
// what a subscriber list change keeps, and that the step's bookkeeping allocates nothing. tick.cpp is checked as source
// (its hooks need the game). Prints the sample server line (crates/kiln-manage/src/logs.rs reads the same line).
#include <atomic>
#include <cstdio>
#include <cmath>
#include <cstring>
#include <limits>
#include <fstream>
#include <memory>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include "../src/tick_corrections.h"
#include "../src/tick_hold.h"
#include "../src/tick_recent.h"
#include "../src/tick_stats.h"
#include "../src/tickstats_internal.h"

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

    // ---- kiln.internal.tickstats.host v2: native hold stack, last_slow across server steps, and TSan concurrency ----
    {
        using namespace kiln::tick::hold;
        check(KILN_TICKSTATS_HOST_VERSION == 5u && sizeof(KilnTickStatsHostApi) == 88 &&
                  offsetof(KilnTickStatsHostApi, note_slow) == 8 && offsetof(KilnTickStatsHostApi, enter_hold) == 16 &&
                  offsetof(KilnTickStatsHostApi, leave_hold) == 24 &&
                  offsetof(KilnTickStatsHostApi, current_hold) == 32 &&
                  offsetof(KilnTickStatsHostApi, last_slow) == 40 &&
                  offsetof(KilnTickStatsHostApi, prediction_state) == 48 && offsetof(KilnTickStatsHostApi, note_gc) == 56 &&
                  offsetof(KilnTickStatsHostApi, slow_within) == 64 &&
                  offsetof(KilnTickStatsHostApi, note_step_top) == 72 &&
                  offsetof(KilnTickStatsHostApi, prediction_corrections) == 80 &&
                  sizeof(KilnPredictionCorrections) == 96 && offsetof(KilnPredictionCorrections, handler) == 32,
              "tickstats.host v5 layout: v1-v4 offsets unchanged, v5 entries appended, KilnPredictionCorrections is 96 bytes");

        check_eq(format_sub_hold_label("service:kiln-content.dll"), "kiln service kiln-content.dll",
                 "hold label strips service: prefix");
        check_eq(format_sub_hold_label("plugin:kiln-emf.dll"), "kiln plugin kiln-emf.dll",
                 "hold label formats plugin: prefix");
        check_eq(format_sub_hold_label("host"), "kiln service host", "hold label formats host owner");
        check_eq(format_sub_hold_label(""), "kiln service kiln", "hold label formats empty owner");
        const std::string long_owner = "service:" + std::string(70, 'x');
        check(format_sub_hold_label(long_owner).size() == kHoldNameCap - 1,
              "overlong hold label is clamped to 63 bytes");

        // Single-threaded stack behavior: empty/null, nesting up to depth 4, overflow, mismatched leave, UTF-8 cuts.
        NativeHoldState holds;
        char buf[kHoldNameCap];
        buf[0] = 'X';
        check(holds.current(buf, sizeof buf) == 0 && buf[0] == '\0', "idle hold reports 0 and NUL-terminates");
        check(holds.current(nullptr, sizeof buf) == 0 && holds.current(buf, 0) == 0,
              "null/zero-cap current_hold returns 0 safely");
        check(holds.enter(nullptr, 5) == 0 && holds.enter("abc", 0) == 0 && holds.depth() == 0,
              "null/empty enter_hold returns 0");

        const uint64_t t1 = holds.enter("kiln service kiln-saves.dll", 27);
        check(t1 != 0 && holds.depth() == 1, "enter_hold pushes depth 1");
        size_t n = holds.current(buf, sizeof buf);
        check(n == 27 && std::string(buf, n) == "kiln service kiln-saves.dll" && buf[n] == '\0',
              "current_hold reads active hold label");

        const uint64_t t2 = holds.enter("kiln-build voxel save", 21);
        const uint64_t t3 = holds.enter("hold-3", 6);
        const uint64_t t4 = holds.enter("hold-4", 6);
        check(t2 != 0 && t3 != 0 && t4 != 0 && holds.depth() == kHoldMaxDepth, "nested holds up to depth 4");
        check(holds.enter("overflow-5", 10) == 0 && holds.depth() == kHoldMaxDepth,
              "5th nested enter_hold returns 0 without corrupting stack");
        n = holds.current(buf, sizeof buf);
        check(n == 6 && std::string(buf, n) == "hold-4", "top of stack is hold-4");

        // Mismatched / zero tokens are no-ops.
        holds.leave(0);
        holds.leave(999999);
        holds.leave(t1);  // out-of-order: t4 is on top
        check(holds.depth() == kHoldMaxDepth && holds.current(buf, sizeof buf) == 6 && std::string(buf, 6) == "hold-4",
              "zero, bogus, and out-of-order leave_hold tokens are no-ops");

        // LIFO pops restore each outer hold cleanly.
        holds.leave(t4);
        check(holds.current(buf, sizeof buf) == 6 && std::string(buf, 6) == "hold-3", "pop t4 restores hold-3");
        holds.leave(t3);
        check(holds.current(buf, sizeof buf) == 21 && std::string(buf, 21) == "kiln-build voxel save",
              "pop t3 restores kiln-build voxel save");
        holds.leave(t2);
        check(holds.current(buf, sizeof buf) == 27 && std::string(buf, 27) == "kiln service kiln-saves.dll",
              "pop t2 restores kiln service kiln-saves.dll");
        holds.leave(t1);
        check(holds.depth() == 0 && holds.current(buf, sizeof buf) == 0, "pop t1 returns to idle");

        // UTF-8 boundary clamping on enter and small-cap current.
        std::string utf8_long(62, 'a');
        utf8_long += "\xc3\xa9tape";
        const uint64_t tu = holds.enter(utf8_long.data(), utf8_long.size());
        check(tu != 0, "enter_hold accepts long UTF-8 string");
        n = holds.current(buf, sizeof buf);
        check(n == 62 && std::string(buf, n) == std::string(62, 'a'),
              "enter_hold cuts overlong UTF-8 at a character boundary");
        holds.leave(tu);

        const std::string short_utf8 = "ab\xc3\xa9";  // 4 bytes: a, b, 0xC3, 0xA9
        const uint64_t ts = holds.enter(short_utf8.data(), short_utf8.size());
        char tiny[3] = {'?', '?', '?'};
        n = holds.current(tiny, sizeof tiny);
        check(n == 2 && std::string(tiny, n) == "ab" && tiny[2] == '\0',
              "small-cap current_hold cuts cleanly at a UTF-8 boundary");
        holds.leave(ts);

        // HoldGuard unwinds leaked inner holds (simulating SEH fault inside a callback).
        {
            const HoldGuard outer(holds, "kiln service faulted", 20);
            check(holds.depth() == 1, "HoldGuard enters outer hold");
            const uint64_t leaked = holds.enter("leaked inner hold", 17);
            check(leaked != 0 && holds.depth() == 2, "inner hold pushed before simulated fault");
        }
        check(holds.depth() == 0 && holds.current(buf, sizeof buf) == 0,
              "HoldGuard unwinds leaked inner hold cleanly on scope exit");

        // Off-thread gating (as tick.cpp enforces with on_tick_thread()).
        {
            const std::thread::id server_tid = std::this_thread::get_id();
            auto enter_gated = [&](const char* name, size_t len) -> uint64_t {
                return std::this_thread::get_id() == server_tid ? holds.enter(name, len) : 0;
            };
            auto leave_gated = [&](uint64_t tok) {
                if (tok != 0 && std::this_thread::get_id() == server_tid) holds.leave(tok);
            };
            const uint64_t tok = enter_gated("kiln-build voxel save", 21);
            check(tok != 0, "server thread enters hold");
            uint64_t off_tok = 99;
            std::string off_seen;
            std::thread other([&] {
                off_tok = enter_gated("off-thread", 10);
                leave_gated(tok);  // off-thread leave must be ignored
                char obuf[kHoldNameCap]{};
                const size_t on = holds.current(obuf, sizeof obuf);
                off_seen.assign(obuf, on);
            });
            other.join();
            check(off_tok == 0, "off-thread enter_hold returns 0");
            check_eq(off_seen, "kiln-build voxel save",
                     "off-thread leave_hold is ignored and current_hold reads the server hold");
            leave_gated(tok);
            check(holds.depth() == 0, "server thread leaves hold cleanly");
        }

        // LastSlowState across server steps (including pre-Host current-step slow and clean clear).
        {
            LastSlowState last_slow;
            float ms = 99.0f;
            check(last_slow.read_for_thread(true, nullptr, 0, 0.0f, buf, sizeof buf, &ms) == 0 && ms == 0.0f,
                  "last_slow starts empty");

            // Step 1: voxel save records 3512.5 ms during step; step 1 finishes and publishes it.
            HostSlow step1;
            note(step1, "kiln-build voxel save", 21, 3512.5f);
            last_slow.publish(step1.name, step1.len, step1.ms);

            // Start of Step 2 (current step empty): HostedPause.Stepped on server thread sees Step 1's slow.
            HostSlow step2;
            n = last_slow.read_for_thread(true, step2.name, step2.len, step2.ms, buf, sizeof buf, &ms);
            check(n == 21 && std::string(buf, n) == "kiln-build voxel save" && ms == 3512.5f,
                  "step 2 sees step 1's native note_slow");

            // Off-thread read also sees Step 1's published snapshot and ignores caller-thread cur_ms.
            float off_ms = 0.0f;
            n = last_slow.read_for_thread(false, "client-thread", 13, 9999.0f, buf, sizeof buf, &off_ms);
            check(n == 21 && std::string(buf, n) == "kiln-build voxel save" && off_ms == 3512.5f,
                  "off-thread last_slow reads published server snapshot only");

            // Pre-Host native Pre stall in Step 2 (slower than Step 1): server thread sees Step 2's slower note.
            note(step2, "kiln.content: data packs", 24, 4200.0f);
            n = last_slow.read_for_thread(true, step2.name, step2.len, step2.ms, buf, sizeof buf, &ms);
            check(n == 24 && std::string(buf, n) == "kiln.content: data packs" && ms == 4200.0f,
                  "server thread prefers slower current-step pre-Host note_slow");

            // Null ms_out and zero cap are handled safely.
            check(last_slow.read_for_thread(true, step2.name, step2.len, step2.ms, buf, sizeof buf, nullptr) == 24,
                  "last_slow works with null ms_out");
            ms = 7.0f;
            check(last_slow.read_for_thread(true, step2.name, step2.len, step2.ms, buf, 0, &ms) == 0 && ms == 0.0f,
                  "last_slow with zero cap returns 0 and zeroes ms_out");

            // Step 2 ends fast (no slow note): clears Step 1's stale note before Step 3!
            HostSlow empty_step;
            last_slow.publish(empty_step.name, empty_step.len, empty_step.ms);
            ms = 1.0f;
            check(last_slow.read_for_thread(true, empty_step.name, empty_step.len, empty_step.ms, buf, sizeof buf,
                                            &ms) == 0 &&
                      ms == 0.0f,
                  "a fast step clears last_slow cleanly for the next step");

            // Between-step note (e.g. voxel_save during serverSaveTick after SimStep returns):
            // updates published snapshot directly, keeps max, ignores slower/invalid inputs without clearing.
            last_slow.note("kiln-build voxel save", 21, 3500.0f);
            n = last_slow.read_for_thread(true, empty_step.name, empty_step.len, empty_step.ms, buf, sizeof buf, &ms);
            check(n == 21 && std::string(buf, n) == "kiln-build voxel save" && ms == 3500.0f,
                  "between-step note updates last_slow directly after a fast step");

            last_slow.note("faster-op", 9, 120.0f);
            last_slow.note(nullptr, 0, 9999.0f);
            last_slow.note("nan-op", 6, std::nanf(""));
            last_slow.note("inf-op", 6, std::numeric_limits<float>::infinity());
            const std::string bad_cont(64, '\x80');
            last_slow.note(bad_cont.data(), bad_cont.size(), 9999.0f);
            n = last_slow.read_for_thread(false, nullptr, 0, 0.0f, buf, sizeof buf, &ms);
            check(n == 21 && std::string(buf, n) == "kiln-build voxel save" && ms == 3500.0f,
                  "slower or invalid between-step notes do not overwrite or clear last_slow");

            last_slow.note("kiln-build voxel save", 21, 4100.0f);
            n = last_slow.read_for_thread(false, nullptr, 0, 0.0f, buf, sizeof buf, &ms);
            check(n == 21 && std::string(buf, n) == "kiln-build voxel save" && ms == 4100.0f,
                  "slower cumulative between-step note replaces earlier published value");

            // Next fast step clears the between-step note cleanly at step exit.
            last_slow.publish(empty_step.name, empty_step.len, empty_step.ms);
            check(last_slow.read_for_thread(true, empty_step.name, empty_step.len, empty_step.ms, buf, sizeof buf,
                                            &ms) == 0 &&
                      ms == 0.0f,
                  "next fast step clears between-step last_slow at step exit");
        }

        // Concurrent reader + writer TSan stress test (no races, no torn labels or mismatched (name, ms) pairs).
        {
            NativeHoldState stress_holds;
            LastSlowState stress_slow;
            static const char* const kHoldLabels[] = {
                "kiln-build voxel save",
                "kiln service kiln-saves.dll",
                "kiln service kiln-content.dll",
                "kiln service a-very-long-service-name-spanning-all-eight-words!",
            };
            static const std::pair<const char*, float> kSlowPairs[] = {
                {"kiln-build voxel save", 3500.25f},
                {"kiln.content: data packs", 1850.5f},
                {"kiln service a-very-long-service-name-spanning-all-eight-words!", 912.75f},
            };
            check(std::strlen(kHoldLabels[3]) == kHoldNameCap - 1, "longest stress label fills all 63 bytes");

            std::atomic<bool> stop{false};
            std::atomic<uint64_t> hold_reads{0}, slow_reads{0};
            std::atomic<uint64_t> torn_holds{0}, torn_slows{0};

            std::vector<std::thread> readers;
            for (int r = 0; r < 4; ++r) {
                readers.emplace_back([&] {
                    char rbuf[kHoldNameCap];
                    while (!stop.load(std::memory_order_acquire)) {
                        const size_t hn = stress_holds.current(rbuf, sizeof rbuf);
                        if (hn > 0) {
                            const std::string_view sv(rbuf, hn);
                            bool matched = false;
                            for (const char* valid : kHoldLabels) {
                                if (sv == valid) {
                                    matched = true;
                                    break;
                                }
                            }
                            if (!matched) torn_holds.fetch_add(1, std::memory_order_relaxed);
                            hold_reads.fetch_add(1, std::memory_order_relaxed);
                        }
                        float rms = 0.0f;
                        const size_t sn = stress_slow.read_for_thread(false, nullptr, 0, 0.0f, rbuf, sizeof rbuf, &rms);
                        if (sn > 0) {
                            const std::string_view sv(rbuf, sn);
                            bool matched = false;
                            for (const auto& [vname, vms] : kSlowPairs) {
                                if (sv == vname && rms == vms) {
                                    matched = true;
                                    break;
                                }
                            }
                            if (!matched) torn_slows.fetch_add(1, std::memory_order_relaxed);
                            slow_reads.fetch_add(1, std::memory_order_relaxed);
                        }
                    }
                });
            }

            for (int iter = 0; iter < 25000; ++iter) {
                const char* l0 = kHoldLabels[iter & 3];
                const char* l1 = kHoldLabels[(iter + 1) & 3];
                const uint64_t a = stress_holds.enter(l0, std::strlen(l0));
                const uint64_t b = stress_holds.enter(l1, std::strlen(l1));
                if ((iter & 7) == 0) {
                    const auto& [sname, sms] = kSlowPairs[iter % 3];
                    stress_slow.publish(sname, std::strlen(sname), sms);
                } else if ((iter & 7) == 2) {
                    const auto& [sname, sms] = kSlowPairs[(iter + 1) % 3];
                    stress_slow.note(sname, std::strlen(sname), sms);
                } else if ((iter & 7) == 4) {
                    stress_slow.clear();
                }
                stress_holds.leave(b);
                stress_holds.leave(a);
            }

            stop.store(true, std::memory_order_release);
            for (auto& th : readers) th.join();

            check(torn_holds.load() == 0, "TSan stress: zero torn native hold labels across concurrent readers");
            check(torn_slows.load() == 0, "TSan stress: zero torn last_slow (name, ms) pairs across concurrent readers");
            check(stress_holds.depth() == 0, "TSan stress: hold stack balanced after writer completes");
        }
    }

    // ---- worst.gcMs, rollbacks and the recent gap (0.2.0-dev.33.28) ----
    {
        HostSlow h;
        note_gc(h, 0.0f);
        note_gc(h, -1.0f);
        note_gc(h, std::numeric_limits<float>::infinity());
        check(h.gc_ms == 0, "note_gc ignores what is not a positive time");
        note_gc(h, 12.5f);
        note_gc(h, 3.0f);
        check(h.gc_ms == 12.5f && h.ms == 0, "a step's pause only grows, and names no handler");

        Line l;
        l.has_worst = true;
        const std::string plain = format(l);
        check(plain.find("gcMs") == std::string::npos && plain.find("rollbacks") == std::string::npos,
              "no pause and no prediction world: the line keeps its older shape");
        l.worst_host_slow = h;
        check(format(l).find(",\"gcMs\":12.500}") != std::string::npos, "gcMs: inside worst, also without a slow handler");
        note(l.worst_host_slow, "kiln pets", 9, 80.0f);
        check(format(l).find("\"hostSlow\":{\"name\":\"kiln pets\",\"ms\":80.000},\"gcMs\":12.500}") != std::string::npos,
              "gcMs follows hostSlow");
        Line r;
        r.has_rollbacks = true;
        r.rollbacks = 48.25;
        check(format(r).find(",\"rollbacks\":48.25}") != std::string::npos, "the prediction line says its rollbacks per second");
        check(!section_key_ok("rollbacks"), "a section may not take the line's key");

        check(prediction_step_ns(0.25) == 250000 && prediction_step_ns(40.0) == 1000000 && prediction_step_ns(0) == 0 &&
                  prediction_step_ns(-1) == 0,
              "a prediction step counts at most 1 ms: one stall does not hide what a usual step costs");

        RecentGap g;
        float ms = -1, age = -1;
        g.get(1000.0, &ms, &age);
        check(ms == 0 && age == 0, "no gap yet");
        g.add(20.0f, 1000.0);
        g.add(105.0f, 2000.0);
        g.add(30.0f, 3000.0);
        g.get(20000.0, &ms, &age);
        check(ms == 105.0f && age == 18000.0f, "the longest gap and how long ago it ended");
        g.add(50.0f, 40000.0);
        g.get(65000.0, &ms, &age);
        check(ms == 50.0f && age == 25000.0f, "a gap older than a minute is gone");
        g.get(200000.0, &ms, &age);
        check(ms == 0 && age == 0, "after a long stand-still there is none");
        g.add(7.0f, 4 * RecentGap::kSlots * RecentGap::kSlotMs);  // the first gaps' slot again, four minutes on
        g.get(241000.0, &ms, &age);
        check(ms == 7.0f, "a slot used again starts from the new gap");
    }

    // ---- this thread's slow parts of late (tick_recent.h: tickstats.host v4 slow_within) ----
    {
        kiln::tick::recent::Ring r;
        char out[64] = {};
        float ms = -1;
        check(r.longest(0, out, sizeof out, &ms) == 0 && ms == 0, "nothing noted: nothing said");
        r.note("old", 3, 900, 1000);
        r.note("content: ready check", 20, 1447, 5000);
        r.note("content: callbacks", 18, 770, 5800);
        size_t n = r.longest(2000, out, sizeof out, &ms);
        check(std::string(out, n) == "content: ready check" && ms == 1447, "the longest of the parts that ended since then");
        n = r.longest(5500, out, sizeof out, &ms);
        check(std::string(out, n) == "content: callbacks" && ms == 770, "one that ended before the wait is not in it");
        check(r.longest(6000, out, sizeof out, &ms) == 0 && ms == 0, "none since: none");
        check(r.longest(0, out, 4, &ms) == 4 && std::string(out, 4) == "cont", "a short buffer cuts the name");
        const std::string longname(100, 'x');
        r.note(longname.c_str(), longname.size(), 2000, 6100);
        check(r.longest(0, out, sizeof out, &ms) == 63, "a name is kept to 63 bytes");
        for (int i = 0; i < 40; ++i) r.note("p", 1, 60, 7000 + i);
        check(r.longest(0, out, sizeof out, &ms) == 1 && ms == 60, "only the last parts are kept");
    }

    // ---- hosted rollback correction measurement (tick_corrections.h: tickstats.host v5) ----
    {
        using namespace kiln::tick::corrections;
        auto fp = [](double m) -> int64_t { return static_cast<int64_t>(std::llround(m * 4294967296.0)); };

        // TeleportCount hash matches the reflected component name.
        check(kTeleportCountHash == 0xbffe34efu, "TeleportCount FNV-1a-32 hash matches keen::ecs::TeleportCount");

        // pick_dominant: game step, world jobs, native sub, managed StepTop (even < 50 ms), host fallback, note_slow refinement.
        {
            StepTop empty{};
            const Dominant d_game = pick_dominant(8.0f, 0.2f, 0.3f, "kiln service kiln-items.dll", 1.1f, empty, nullptr, 0, 0);
            check_eq(std::string(d_game.name, d_game.len), "game step", "game step wins when largest");
            check(d_game.ms == 8.0f, "game step carries its own ms");

            const Dominant d_wait = pick_dominant(5.0f, 14.0f, 0.3f, "kiln service kiln-items.dll", 1.1f, empty, nullptr, 0, 0);
            check_eq(std::string(d_wait.name, d_wait.len), "game world jobs", "world jobs wins when WaitWorldJobs dominated");

            const Dominant d_nat = pick_dominant(5.0f, 0.2f, 33.7f, "kiln service kiln-gameplay.dll", 1.1f, empty, nullptr, 0, 0);
            check_eq(std::string(d_nat.name, d_nat.len), "kiln service kiln-gameplay.dll", "slowest native sub wins");

            StepTop top{};
            top.note("mod foo (Post)", 14, 44.5f);
            const Dominant d_host = pick_dominant(6.0f, 0.2f, 0.3f, "kiln service kiln-items.dll", 46.0f, top, nullptr, 0, 0);
            check_eq(std::string(d_host.name, d_host.len), "mod foo (Post)", "managed StepTop names the winning Post handler below 50 ms");
            check(d_host.ms == 44.5f, "managed StepTop carries its own ms");

            // Host won overall (spread across many small handlers) with no single handler >= threshold.
            const Dominant d_spread = pick_dominant(5.0f, 0.2f, 0.3f, "kiln service kiln-items.dll", 18.0f, empty, nullptr, 0, 0);
            check_eq(std::string(d_spread.name, d_spread.len), "kiln service host", "host fallback when no single handler crossed StepTop");

            // Finer native note_slow refines a native service bucket.
            const Dominant d_ref = pick_dominant(0.1f, 0.0f, 1400.0f, "kiln service kiln-content.dll", 1.0f, empty,
                                                 "kiln.content: ready", 19, 1200.0f);
            check_eq(std::string(d_ref.name, d_ref.len), "kiln.content: ready", "note_slow refines winning native bucket");
        }

        // ServerStepRing: 500 ms window cutoff, max total_ms + max non-paused gap_ms across window, wraparound, clear.
        {
            ServerStepRing ring;
            StepSample s{};
            check(!ring.longest_before(1000.0, kWindowMs, &s), "empty ring reports no server step");
            ring.record(400.0, 90.0f, 95.0f, 80.0f, "old stall", 9);   // outside 500 ms window at t=1000
            ring.record(600.0, 48.0f, 50.0f, 44.0f, "mod a (Post)", 12);
            ring.record(800.0, 12.0f, 120.0f, 6.0f, "game step", 9);   // huge gap (between-step stall), small step
            ring.record(950.0, 20.0f, 21.0f, 18.0f, "mod b (Pre)", 11);
            check(ring.longest_before(1000.0, kWindowMs, &s), "finds steps inside the 500 ms window");
            check(s.total_ms == 48.0f && s.top_ms == 44.0f && std::string(s.name, s.name_len) == "mod a (Post)",
                  "picks the step with the largest total_ms inside 500 ms, ignoring older 90 ms stall");
            check(s.gap_ms == 120.0f, "carries the largest non-paused gap in the 500 ms window");

            // Wraparound past kServerSteps.
            for (int i = 0; i < 100; ++i) ring.record(2000.0 + i * 16.0, 6.0f, 16.7f, 5.0f, "game step", 9);
            check(ring.longest_before(3584.0, kWindowMs, &s) && s.total_ms == 6.0f, "ring wraps cleanly past 64 steps");

            ring.clear();
            check(!ring.longest_before(3584.0, kWindowMs, &s), "clear empties every slot");
        }

        // PredictionTracker: exact match, sub-threshold, rollback > 0.25 m, multi-step replay (no double-count),
        // in-place correction, teleport filter, entity switch, accumulator take-and-reset.
        {
            ServerStepRing srv;
            CorrectionAccumulator acc;
            PredictionTracker tr;
            uint8_t live_tc = 2;
            int tc_reads = 0;
            auto read_tc = [&](uint8_t* out) {
                ++tc_reads;
                *out = live_tc;
                return true;
            };

            srv.record(900.0, 58.0f, 60.0f, 52.0f, "mod heavy (Post)", 16);
            int64_t p100[3] = {fp(10.0), fp(0.0), fp(0.0)};
            int64_t p101[3] = {fp(10.1), fp(0.0), fp(0.0)};
            int64_t p102[3] = {fp(10.2), fp(0.0), fp(0.0)};

            check(!tr.wants_pre(1, 100), "no prior tick before first record_post");
            check(!tr.has_teleports(1), "no TeleportCount baseline before first record_post");
            tr.record_post(1, 100, p100, true, live_tc);
            check(tr.wants_pre(1, 101) && tr.has_teleports(1), "wants_pre and has_teleports once tick 100 is recorded");

            // Normal forward step: pred_storage still holds p100 (bit-for-bit identical) -> fast exit, zero tc reads.
            tr.check_pre(1, 101, p100, read_tc, 1000.0, srv, acc);
            check(tc_reads == 0 && acc.take().count == 0, "unchanged position takes fast path without reading TeleportCount");
            // Steady-state Post skips GetComponent (has_tc=false) and carries the entity's baseline TeleportCount forward.
            tr.record_post(1, 101, p101, false, 0);
            tr.record_post(1, 102, p102, false, 0);

            // Sub-threshold server correction (0.20 m <= 0.25 m) -> ignored, zero tc reads.
            int64_t p100_small[3] = {fp(9.80), fp(0.0), fp(0.0)};
            tr.check_pre(1, 101, p100_small, read_tc, 1010.0, srv, acc);
            check(tc_reads == 0 && acc.take().count == 0, "correction <= 0.25 m is ignored without reading TeleportCount");

            // Rollback at tick 100: server pulls player back 0.85 m -> counted, paired with 58 ms server step!
            int64_t p100_srv[3] = {fp(9.15), fp(0.0), fp(0.0)};
            tr.check_pre(1, 101, p100_srv, read_tc, 1020.0, srv, acc);
            check(tc_reads == 1, "TeleportCount read once on > 0.25 m correction");
            // Replay step 101 finishes from p100_srv -> writes re-predicted p101_repred.
            int64_t p101_repred[3] = {fp(9.25), fp(0.0), fp(0.0)};
            tr.record_post(1, 101, p101_repred, true, live_tc);
            // Replay step 102 starts with p101_repred (no server update for 101) -> 0 m delta, NO double-count!
            tr.check_pre(1, 102, p101_repred, read_tc, 1021.0, srv, acc);
            tr.record_post(1, 102, p101_repred, true, live_tc);

            CorrectionSummary sum = acc.take();
            check(sum.count == 1 && std::fabs(sum.max_m - 0.85f) < 0.005f,
                  "rollback correction counted once with exact Euclidean distance");
            check(sum.server_step_ms == 58.0f && sum.handler_ms == 52.0f &&
                      std::string(sum.handler, sum.handler_len) == "mod heavy (Post)",
                  "correction carries the longest server step in the 500 ms before and its dominant handler");
            check(acc.take().count == 0, "take resets accumulator");

            // Intentional teleport: TeleportCount bumps 2 -> 3, moves 500 m -> ignored and clears stale ring!
            live_tc = 3;
            int64_t p_tp[3] = {fp(509.25), fp(0.0), fp(0.0)};
            tr.check_pre(1, 103, p_tp, read_tc, 1050.0, srv, acc);
            check(acc.take().count == 0 && !tr.wants_pre(1, 102),
                  "teleport is ignored and clears pre-teleport ring entries");
            tr.record_post(1, 103, p_tp, true, live_tc);

            // Entity switch resets ring so positions of two entities are never compared.
            check(!tr.wants_pre(2, 104), "entity switch skips comparison");
            tr.record_post(2, 104, p100, true, 0);
            check(tr.wants_pre(2, 105), "new entity begins tracking after first post");
        }

        // TSan concurrency stress: server thread writes ServerStepRing & drains CorrectionAccumulator while
        // prediction thread concurrently triggers > 0.25 m corrections reading ServerStepRing & writing accumulator.
        {
            ServerStepRing srv;
            CorrectionAccumulator acc;
            std::atomic<bool> stop{false};
            std::atomic<uint64_t> recorded{0}, drained{0};

            std::thread server_thr([&] {
                for (int i = 1; i <= 4000; ++i) {
                    const double t = 1000.0 + i * 2.0;
                    const char* nm = (i & 1) ? "mod alpha (Post)" : "kiln service kiln-combat.dll";
                    srv.record(t, 20.0f + static_cast<float>(i % 45), 25.0f, 18.0f, nm, std::strlen(nm));
                    if ((i & 31) == 0) {
                        const CorrectionSummary s = acc.take();
                        drained.fetch_add(s.count, std::memory_order_relaxed);
                    }
                }
                stop.store(true, std::memory_order_release);
            });

            std::thread pred_thr([&] {
                PredictionTracker tr;
                uint32_t tick = 10;
                int64_t a[3] = {fp(0.0), fp(0.0), fp(0.0)};
                int64_t b[3] = {fp(0.60), fp(0.0), fp(0.0)};
                auto tc_ok = [](uint8_t* out) {
                    *out = 1;
                    return true;
                };
                int iter = 0;
                while (!stop.load(std::memory_order_acquire) || iter < 200) {
                    tr.record_post(1, tick, a, true, 1);
                    tr.check_pre(1, tick + 1, b, tc_ok, 1000.0 + (iter % 4000) * 2.0, srv, acc);
                    recorded.fetch_add(1, std::memory_order_relaxed);
                    ++tick;
                    ++iter;
                }
            });

            server_thr.join();
            pred_thr.join();
            drained.fetch_add(acc.take().count, std::memory_order_relaxed);
            check(drained.load() == recorded.load() && recorded.load() >= 200,
                  "TSan concurrent stress: zero lost corrections between prediction writer and server drainer");
        }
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
    const std::string note_slow_body = body("void KILN_CALL tickstats_note_slow(");
    check(note_slow_body.find("stats::note(t_host_slow, name, len, ms);") != std::string::npos &&
              note_slow_body.find("t_server_step_depth == 0") != std::string::npos &&
              note_slow_body.find("g_last_slow.note(name, len, ms);") != std::string::npos &&
              note_slow_body.find("worldinfo::server_world()") != std::string::npos,
          "tickstats_note_slow copies into t_host_slow during a step and updates g_last_slow directly between server steps");
    check(src.find("t_host_slow.ms = t_host_slow.gc_ms = 0;") != std::string::npos, "each step starts without a GC pause");
    check(other.find("kind == KILN_WORLD_PREDICTION && K.step > 1 && !fresh && info.clock <= K.prev_clock") != std::string::npos,
          "a rollback: a prediction step whose clock did not go forward (not only back)");
    check(other.find("stats::prediction_step_ns(t2 - t1)") != std::string::npos,
          "prediction_ns: the game's own part of a prediction step, without Kiln's Pre and Post");
    check(server.find("g_gaps.add(gap, t0);") != std::string::npos &&
              body("KilnResult KILN_CALL tickstats_prediction_state(").find("!on_tick_thread()") != std::string::npos,
          "the recent gap is the server world's and read on its thread");
    const std::string rem = body("KilnResult KILN_CALL tickstats_remove(");
    check(rem.find("std::lock_guard calls(g_section_calls);") != std::string::npos, "remove_section waits for a running line");

    // kiln.internal.tickstats.host v2 wiring in tick.cpp: hold stack around server Pre/Post and step-boundary last_slow
    check(src.find("#include \"tick_hold.h\"") != std::string::npos &&
              src.find("&tickstats_enter_hold") != std::string::npos &&
              src.find("&tickstats_leave_hold") != std::string::npos &&
              src.find("&tickstats_current_hold") != std::string::npos &&
              src.find("&tickstats_last_slow") != std::string::npos,
          "tick.cpp wires v2 enter_hold/leave_hold/current_hold/last_slow into kTickStatsHost");
    check(src.find("&tickstats_slow_within,") != std::string::npos &&
              body("void KILN_CALL tickstats_note_slow(").find("t_recent_slow.note(name, len, ms, now_ms());") != std::string::npos,
          "tick.cpp wires v4 slow_within, fed by every note_slow of the thread");
    check(server.find("const ServerStepAttributionScope step_attr;") != std::string::npos,
          "server_step unwinds leaked holds and publishes last_slow at step exit");
    const std::string run_pre_body = body("void run(");
    const std::string run_post_body = body("void run_post(");
    check(run_pre_body.find("hold::HoldGuard hold(g_hold, s->hold_label.data(), s->hold_label.size());") !=
                  std::string::npos &&
              run_post_body.find("hold::HoldGuard hold(g_hold, s->hold_label.data(), s->hold_label.size());") !=
                  std::string::npos,
          "server Pre and Post subscribers push/pop cached hold_label without per-tick allocation");
    const std::string begin_body = body("void begin_world(");
    const size_t begin_hold_clear = begin_body.find("g_hold.clear();");
    const size_t begin_slow_clear = begin_body.find("g_last_slow.clear();");
    const size_t begin_publish = begin_body.find("g_idle.publish(");
    check(begin_hold_clear != std::string::npos && begin_slow_clear != std::string::npos &&
              begin_publish != std::string::npos && begin_hold_clear < begin_publish &&
              begin_slow_clear < begin_publish,
          "begin_world clears hold and last_slow before publishing a new server world");
    const std::string enter_hold_body = body("uint64_t KILN_CALL tickstats_enter_hold(");
    check(enter_hold_body.find("!on_tick_thread()") != std::string::npos &&
              enter_hold_body.find("!worldinfo::server_world()") != std::string::npos &&
              body("void KILN_CALL tickstats_leave_hold(").find("!on_tick_thread()") != std::string::npos,
          "enter_hold and leave_hold ignore calls off the server world's thread (and enter_hold requires a live server world)");

    // kiln.internal.tickstats.host v5 wiring in tick.cpp: server step ring + hosted rollback correction probe
    check(src.find("#include \"tick_corrections.h\"") != std::string::npos &&
              src.find("&tickstats_note_step_top,") != std::string::npos &&
              src.find("&tickstats_prediction_corrections,") != std::string::npos,
          "tick.cpp wires v5 note_step_top and prediction_corrections into kTickStatsHost");
    check(server.find("record_server_step_ring(") != std::string::npos &&
              other.find("g_pred_corr.check_pre(") != std::string::npos &&
              other.find("g_pred_corr.record_post(") != std::string::npos &&
              other.find("worldinfo::server_world() != 0") != std::string::npos,
          "tick.cpp feeds ServerStepRing on hosted server steps and probes prediction only while hosting");
    check(begin_body.find("g_srv_steps.clear();") != std::string::npos &&
              begin_body.find("g_corr_acc.clear();") != std::string::npos &&
              begin_body.find("g_pred_corr.reset();") != std::string::npos,
          "begin_world clears correction ring and accumulator for each new world");
    check(body("KilnResult KILN_CALL tickstats_prediction_corrections(").find("!on_tick_thread()") != std::string::npos,
          "prediction_corrections requires the server world's thread");

    std::printf("%d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
