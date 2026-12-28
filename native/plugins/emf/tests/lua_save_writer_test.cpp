// SPDX-License-Identifier: MIT
// The thread that writes the Lua mods' saved data (lua/src/lua_host/save_writer.h), host only: no game, no Wine, no Lua
// (lua/tests/test_lua_saves.cpp has it inside the Lua host).
//  - put returns while the disk is slow; the newest text of a file wins, one waits per file; files keep their order;
//  - a waiting text can be read, also while it is written; many threads may ask;
//  - a failed write stays and is tried again; flush waits for a slow disk, not for one that refuses; stop drains, within
//    its time, and what is left is still written; without a thread nothing is taken.
#include <atomic>
#include <chrono>
#include <cstdio>
#include <map>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#include "../lua/src/lua_host/save_writer.h"

using emf::lua::SaveHooks;
using emf::lua::SaveWriter;

namespace {
int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL: %s\n", what);
    }
}
double ms_since(std::chrono::steady_clock::time_point t0) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
}
void nap(int ms) { std::this_thread::sleep_for(std::chrono::milliseconds(ms)); }

struct FakeDisk {
    std::mutex mu;
    std::map<std::wstring, std::string> files;
    std::vector<std::wstring> order;
    std::atomic<int> delay_ms{0}, failed{0}, slow{0}, slow_waited{0};
    std::atomic<bool> fails{false};
    SaveHooks hooks() {
        SaveHooks h;
        h.write = [this](const std::wstring& file, const std::string& text) {
            if (const int d = delay_ms) nap(d);
            std::lock_guard<std::mutex> l(mu);
            order.push_back(file);
            if (fails) return false;
            files[file] = text;
            return true;
        };
        h.failed = [this](const std::string&, const std::wstring&) { ++failed; };
        h.slow = [this](const std::string&, const std::wstring&, double, bool waited) { ++(waited ? slow_waited : slow); };
        h.slow_ms = 1e9;
        h.retry_ms = h.flush_retry_ms = 10;
        h.retry_max_ms = 20;
        return h;
    }
    std::string at(const std::wstring& file) {
        std::lock_guard<std::mutex> l(mu);
        return files.count(file) ? files[file] : "";
    }
    size_t writes() {
        std::lock_guard<std::mutex> l(mu);
        return order.size();
    }
};
}  // namespace

int main() {
    {
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        check(w.flush(500, true) == 0 && w.closed(), "closing the world also closes an empty writer");
        bool failed = false;
        check(!w.put("m", L"a", "stale", &failed) && failed && d.writes() == 0,
              "a late handoff is refused, including a synchronous fallback");
        w.server_step();
        check(!w.closed() && w.put("m", L"b", "next", &failed) && !failed && w.stop(5000) == 0 &&
                  d.writes() == 1 && d.at(L"b") == "next", "the next server can save again");
    }
    {
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        d.fails = true;
        w.put("one", L"C:\\Game\\config\\keeper\\000a.txt", "old");
        check(w.flush(5000) == 1, "the first write failed");
        std::string text;
        const auto alias = L"c:/game/config/KEEPER/000A.TXT";
        check(w.failing(alias) && w.waiting(alias, text) && text == "old", "the same Windows file has one failure and text");
        w.put("two", alias, "new");
        check(w.flush(5000) == 1 && d.failed == 1 && w.waiting(L"C:\\Game\\config\\keeper\\000a.txt", text) && text == "new",
              "another caller using a different spelling replaces the failed text");
        d.fails = false;
        check(w.stop(5000) == 0 && d.at(L"C:\\Game\\config\\keeper\\000a.txt") == "new",
              "an older failed write cannot overtake the replacement on retry");
    }
    {
        std::atomic<bool> scanning{false}, release{false};
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        w.ask([&] {
            scanning = true;
            while (!release) nap(1);
        });
        for (int i = 0; i < 1000 && !scanning; ++i) nap(5);
        check(scanning, "a folder scan is in progress");
        const auto t0 = std::chrono::steady_clock::now();
        check(w.flush(500) == 0 && w.stop(500) == 0 && ms_since(t0) < 300,
              "with no saves, neither a world stop nor exit waits for a blocked folder scan");
        check(!w.put("m", L"a", "late"), "after a clean stop the caller writes even if a scan has not finished");
        release = true;
    }
    {
        FakeDisk d;
        SaveWriter w;
        check(!w.put("m", L"a", "x") && d.writes() == 0, "without a thread nothing is taken");
        SaveHooks h = d.hooks();
        h.spawn = [](std::function<void()>) -> std::thread { throw std::runtime_error("no thread"); };
        check(!w.start(h) && !w.put("m", L"a", "x"), "a thread that cannot start: nothing is taken");
        check(w.flush(1000) == 0 && w.stop(1000) == 0, "and nothing to wait for");
    }
    {
        FakeDisk d;
        SaveWriter w;
        check(w.start(d.hooks()) && w.start(d.hooks()), "started, once");
        d.delay_ms = 300;
        const auto t0 = std::chrono::steady_clock::now();
        w.put("m", L"a", "0");
        nap(50);  // "0" is being written now
        w.put("m", L"b", "b");
        w.put("m", L"c", "c");
        for (int i = 1; i <= 200; ++i) w.put("m", L"a", std::to_string(i));
        check(ms_since(t0) < 250, "put returns while the disk is slow");
        std::string t;
        check(w.waiting(L"a", t) && t == "200", "the newest text can be read while an older one is written");
        check(!w.waiting(L"z", t), "nothing waits for a file nobody wrote");
        d.delay_ms = 0;
        check(w.flush(10000) == 0, "flush: everything is on the disk");
        check(d.at(L"a") == "200" && d.at(L"b") == "b" && d.at(L"c") == "c", "with the newest texts");
        check(d.order == std::vector<std::wstring>({L"a", L"b", L"c", L"a"}), "one write per waiting file, in their order");
        check(!w.waiting(L"a", t), "nothing waits after it");
    }
    {
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        d.fails = true;
        w.put("m", L"a", "1");
        auto t0 = std::chrono::steady_clock::now();
        check(w.flush(20000) == 1 && ms_since(t0) < 10000, "a disk that refuses does not hold a flush up for its whole time");
        std::string t;
        check(w.failing(L"a") && w.waiting(L"a", t) && t == "1", "the file is failing, and its text is kept");
        w.put("m", L"a", "2");
        check(w.failing(L"a"), "still, with a newer text");
        check(d.failed == 1, "the first failure of a row is told once");
        d.fails = false;
        for (int i = 0; i < 1000 && w.failing(L"a"); ++i) nap(5);
        check(d.at(L"a") == "2" && !w.failing(L"a"), "tried again by itself until it works, with the newest text");
        d.fails = true;
        w.put("m", L"a", "3");
        w.flush(20000);
        check(d.failed == 2, "a new row of failures is told again");
        d.fails = false;
        check(w.stop(10000) == 0 && d.at(L"a") == "3", "stop writes what waits");
        check(!w.put("m", L"a", "4") && !w.start(d.hooks()), "after it nothing is taken, and no thread starts");
    }
    {
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        d.delay_ms = 400;
        w.put("m", L"a", "1");
        const auto t0 = std::chrono::steady_clock::now();
        check(w.stop(50) == 1 && ms_since(t0) < 350, "stop waits no longer than it was told");
        check(w.put("m", L"b", "2"), "the thread goes on, and takes what still comes");
        for (int i = 0; i < 1000 && d.at(L"b").empty(); ++i) nap(5);
        check(d.at(L"a") == "1" && d.at(L"b") == "2", "and it all reaches the disk");
    }
    {
        FakeDisk d;
        SaveWriter w;
        SaveHooks h = d.hooks();
        h.slow_ms = 20;
        w.start(h);
        d.delay_ms = 60;
        w.put("m", L"a", "1");
        for (int i = 0; i < 1000 && !d.slow; ++i) nap(5);
        w.put("m", L"a", "2");
        w.flush(10000);
        for (int i = 0; i < 1000 && !d.slow_waited; ++i) nap(5);
        check(d.slow == 1 && d.slow_waited == 1, "a slow write is told, and whether a flush waited for it");
    }
    {
        FakeDisk d;
        SaveWriter w;
        std::atomic<int> done{0};
        const auto count = [&] { ++done; };
        check(!w.ask(count) && !w.running(), "no thread: no job is taken");
        w.start(d.hooks());
        d.delay_ms = 100;
        w.put("m", L"a", "1");
        std::string at_job;
        check(w.running() && w.ask([&] { at_job = d.at(L"b"); ++done; throw std::runtime_error("a job that fails"); }), "a job is taken");
        w.put("m", L"b", "2");
        check(!w.ask(count), "one at a time");
        for (int i = 0; i < 1000 && !done; ++i) nap(5);
        check(done == 1 && at_job == "2", "it runs once, after the writes that are due");
        w.put("m", L"a", "3");
        check(w.flush(10000) == 0 && d.at(L"a") == "3", "and one that fails does not end the thread");
        w.stop(10000);
        check(!w.ask(count) && !w.running(), "after stop no job is taken");
    }
    {   // four threads save and read their files while one flushes: the last texts arrive (the sanitizers look on)
        FakeDisk d;
        SaveWriter w;
        w.start(d.hooks());
        std::atomic<int> older{0};
        std::vector<std::thread> threads;
        for (int k = 0; k < 4; ++k)
            threads.emplace_back([&, k] {
                const std::wstring file(1, static_cast<wchar_t>(L'a' + k));
                for (int i = 0; i < 2000; ++i) {
                    if (i % 97 == 0) d.fails = !d.fails;
                    w.put("m", file, std::to_string(i));
                    std::string t;
                    if (w.waiting(file, t) && t != std::to_string(i)) ++older;
                    (void)w.failing(file);
                }
            });
        for (int i = 0; i < 20; ++i) w.flush(5);
        for (auto& t : threads) t.join();
        d.fails = false;
        check(w.flush(20000) == 0 && older == 0, "a file read while it waits is never an older text");
        for (const wchar_t* f : {L"a", L"b", L"c", L"d"}) check(d.at(f) == "1999", "many threads: the last text arrives");
    }
    std::printf("lua_save_writer_test: %d checks, %d failures\n", checks, failures);
    return failures != 0;
}
