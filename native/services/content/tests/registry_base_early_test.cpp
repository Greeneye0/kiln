// SPDX-License-Identifier: MIT
// kiln.content registry stage: B3 early background base-cache reader race tests (stage first, timeout,
// shutdown/cancel, file replaced during/after read, corrupt/wrong-fingerprint) and Step 4 lock-free
// decode progress counter tests (unit + live Model::fill / try_load_or_update under TSan). No game, no Wine.
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <unistd.h>
#include <vector>

#include "../registry/base_early.h"
#include "../registry/base_parts.h"
#include "../registry/base_progress.h"
#include "../registry/schema_ir.h"

namespace {

using namespace kc::registry;
namespace fs = std::filesystem;

std::atomic<int> g_checks{0};
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    g_checks.fetch_add(1, std::memory_order_relaxed);
}

struct Latch {
    std::mutex mu;
    std::condition_variable cv;
    bool open = false;
    void release() {
        {
            std::lock_guard lk(mu);
            open = true;
        }
        cv.notify_all();
    }
    void wait() {
        std::unique_lock lk(mu);
        cv.wait(lk, [&] { return open; });
    }
};

base_parts::CacheData make_sample_cache(const std::string& fam, const std::string& fp, const std::string& digest,
                                        int stack_val) {
    base_parts::CacheData d;
    d.family = fam;
    d.fingerprint = fp;
    d.digest = digest;
    base_parts::CachedRegistry cr;
    cr.name = "items";
    cr.is_resource_kind = true;
    cr.in_base = true;
    base_parts::CachedResEntry re;
    re.guid = "00000001-0000-4000-8000-000000000001";
    re.name = "Plank";
    re.num = 1001;
    re.has_base_entry = true;
    re.base_entry.id = "game:plank";
    re.base_entry.fields["maxStack"] = Value::integer(stack_val);
    cr.res_entries.push_back(std::move(re));
    d.registries.emplace("items", std::move(cr));
    d.ids["items|game:plank"] = "00000001-0000-4000-8000-000000000001";
    d.nums["items|game:plank"] = 1001;
    d.decoded.insert("items.maxStack");
    return d;
}

std::string serialize_sample(const std::string& fam, const std::string& fp, const std::string& digest, int stack_val) {
    std::string out;
    check(base_parts::serialize(make_sample_cache(fam, fp, digest, stack_val), &out), "serialize sample cache");
    return out;
}

void wait_until_idle(const base_early::EarlyReader& er, int max_ms = 5000) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(max_ms);
    while (er.active()) {
        if (std::chrono::steady_clock::now() > deadline) throw std::runtime_error("EarlyReader did not finish in time");
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
}

void test_early_happy_and_fallback(const fs::path& root) {
    const std::string fam = std::string(64, 'a');
    const std::string fp = std::string(64, '3');
    const std::string digest = std::string(64, 'd');
    const std::string bin = serialize_sample(fam, fp, digest, 42);

    const fs::path dir = root / "happy";
    const fs::path kbc = dir / "cache" / (fam.substr(0, 32) + ".kbc");
    check(base_parts::write_file_atomic(kbc, bin), "write sample kbc");

    // 1. Without cache-last.txt: falls back to newest *.kbc (ignoring .tmp.* siblings).
    {
        check(base_parts::write_file_atomic(dir / "cache" / "zzz.kbc.tmp.123.0", "junk"), "write tmp sibling");
        base_early::EarlyReader er;
        er.start(dir);
        wait_until_idle(er);
        auto got = er.take(fam, fp, std::chrono::milliseconds(500));
        check(got.result == base_early::TakeResult::Hit && got.data.has_value(), "newest *.kbc fallback hit");
        check(got.data->digest == digest, "prefetched digest matches");
        check(got.data->registries.at("items").res_entries[0].base_entry.fields.at("maxStack").i == 42,
              "prefetched value matches");
        // Single-use: second take returns Empty.
        auto second = er.take(fam, fp, std::chrono::milliseconds(50));
        check(second.result == base_early::TakeResult::Empty && !second.data.has_value(), "second take is Empty");
    }

    // 2. With note_written(fam) -> writes cache-last.txt -> picks exact family even if another newer .kbc exists.
    {
        const std::string other_fam = std::string(64, 'b');
        const fs::path other_kbc = dir / "cache" / (other_fam.substr(0, 32) + ".kbc");
        check(base_parts::write_file_atomic(other_kbc, serialize_sample(other_fam, fp, std::string(64, 'e'), 99)),
              "write other kbc");
        base_early::EarlyReader er;
        er.start(dir, fam);
        wait_until_idle(er);
        er.note_written(fam);
        check(fs::is_regular_file(dir / "cache-last.txt"), "note_written wrote cache-last.txt");
        (void)er.take(fam, fp);

        // New reader with empty hint uses cache-last.txt -> gets fam (stack 42), not other_fam!
        base_early::EarlyReader er2;
        er2.start(dir);
        wait_until_idle(er2);
        auto got = er2.take(fam, fp);
        check(got.result == base_early::TakeResult::Hit && got.data.has_value() && got.data->family == fam,
              "cache-last.txt selects exact written family");
    }
}

void test_early_stage_first_and_timeout(const fs::path& root) {
    const std::string fam = std::string(64, 'c');
    const std::string fp = std::string(64, '3');
    const std::string bin = serialize_sample(fam, fp, std::string(64, '1'), 55);
    const fs::path dir = root / "stage_first";
    const fs::path kbc = dir / "cache" / (fam.substr(0, 32) + ".kbc");
    check(base_parts::write_file_atomic(kbc, bin), "write kbc");

    // 1. Stage arrives while worker is paused in read(); worker finishes within budget -> Hit.
    {
        auto entered = std::make_shared<Latch>();
        auto proceed = std::make_shared<Latch>();
        base_early::Ops ops;
        ops.read = [entered, proceed](const fs::path& p, std::string* out, std::string* why) {
            entered->release();
            proceed->wait();
            return base_parts::read_file_shared(p, out, size_t{64} << 20, why);
        };
        base_early::EarlyReader er;
        er.start(dir, fam, std::move(ops));
        entered->wait();
        std::thread releaser([proceed]() {
            std::this_thread::sleep_for(std::chrono::milliseconds(25));
            proceed->release();
        });
        auto got = er.take(fam, fp, std::chrono::milliseconds(500));
        releaser.join();
        check(got.result == base_early::TakeResult::Hit && got.data.has_value(),
              "stage waiting briefly for in-flight worker gets Hit");
    }

    // 2. Stage arrives and worker exceeds max_wait -> returns TimedOut quickly (bounded wait!),
    // EarlyReader is destroyed BEFORE worker unblocks -> zero UAF / zero terminate!
    {
        auto entered = std::make_shared<Latch>();
        auto proceed = std::make_shared<Latch>();
        auto worker_exited = std::make_shared<std::atomic<bool>>(false);
        {
            base_early::Ops ops;
            ops.read = [entered, proceed, worker_exited](const fs::path& p, std::string* out, std::string* why) {
                entered->release();
                proceed->wait();
                const bool ok = base_parts::read_file_shared(p, out, size_t{64} << 20, why);
                worker_exited->store(true, std::memory_order_release);
                return ok;
            };
            base_early::EarlyReader er;
            er.start(dir, fam, std::move(ops));
            entered->wait();
            const auto t0 = std::chrono::steady_clock::now();
            auto got = er.take(fam, fp, std::chrono::milliseconds(40));
            const auto elapsed_ms =
                std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
            check(got.result == base_early::TakeResult::TimedOut && !got.data.has_value(),
                  "slow worker returns TimedOut");
            check(elapsed_ms < 400, "bounded wait returned promptly (ms=" + std::to_string(elapsed_ms) + ")");
        }  // EarlyReader destroyed while detached worker is still blocked!
        proceed->release();
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        while (!worker_exited->load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        check(worker_exited->load(std::memory_order_acquire), "detached worker exited cleanly after EarlyReader destroyed");
    }
}

void test_early_shutdown_and_cancel(const fs::path& root) {
    const std::string fam = std::string(64, 'd');
    const std::string fp = std::string(64, '3');
    const std::string bin = serialize_sample(fam, fp, std::string(64, '2'), 66);
    const fs::path dir = root / "shutdown";
    const fs::path kbc = dir / "cache" / (fam.substr(0, 32) + ".kbc");
    check(base_parts::write_file_atomic(kbc, bin), "write kbc");

    // 1. Shutdown/cancel while worker is in read(): worker unblocks after cancel, cancels before deserialize!
    {
        auto entered = std::make_shared<Latch>();
        auto proceed = std::make_shared<Latch>();
        auto stamp_calls = std::make_shared<std::atomic<int>>(0);
        base_early::Ops ops;
        ops.stamp = [stamp_calls](const fs::path& p) {
            stamp_calls->fetch_add(1, std::memory_order_relaxed);
            return base_parts::file_stamp(p);
        };
        ops.read = [entered, proceed](const fs::path& p, std::string* out, std::string* why) {
            entered->release();
            proceed->wait();
            return base_parts::read_file_shared(p, out, size_t{64} << 20, why);
        };
        base_early::EarlyReader er;
        er.start(dir, fam, std::move(ops));
        entered->wait();
        std::thread releaser([proceed]() {
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
            proceed->release();
        });
        er.cancel_and_wait(std::chrono::milliseconds(500));
        releaser.join();
        // Because cancel was set BEFORE read returned, worker MUST have aborted before the 2nd stamp() call!
        check(stamp_calls->load(std::memory_order_acquire) == 1,
              "cancelled worker aborted right after read without post-stamp/deserialize (stamps=" +
                  std::to_string(stamp_calls->load()) + ")");
        auto got = er.take(fam, fp, std::chrono::milliseconds(50));
        check(got.result == base_early::TakeResult::Empty, "take after cancel returns Empty");
    }

    // 2. Game exits while worker is stuck longer than shutdown timeout -> destructor detaches cleanly, no UAF!
    {
        auto entered = std::make_shared<Latch>();
        auto proceed = std::make_shared<Latch>();
        auto exited = std::make_shared<std::atomic<bool>>(false);
        {
            base_early::Ops ops;
            ops.read = [entered, proceed, exited](const fs::path&, std::string*, std::string*) {
                entered->release();
                proceed->wait();
                exited->store(true, std::memory_order_release);
                return false;
            };
            base_early::EarlyReader er;
            er.start(dir, fam, std::move(ops));
            entered->wait();
            er.cancel_and_wait(std::chrono::milliseconds(20));
        }
        proceed->release();
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        while (!exited->load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        check(exited->load(std::memory_order_acquire), "stuck shutdown worker exited cleanly without UAF");
    }
}

void test_early_file_replaced_and_guards(const fs::path& root) {
    const std::string fam = std::string(64, 'e');
    const std::string fp33 = std::string(64, '3');
    const std::string fp10 = std::string(64, '1');
    const std::string bin_a = serialize_sample(fam, fp33, std::string(64, '7'), 11);
    const std::string bin_b = serialize_sample(fam, fp33, std::string(64, '8'), 22);
    check(bin_a.size() == bin_b.size() && bin_a != bin_b, "bin_a and bin_b have identical size but different content");

    const fs::path dir = root / "replaced";
    const fs::path kbc = dir / "cache" / (fam.substr(0, 32) + ".kbc");
    check(base_parts::write_file_atomic(kbc, bin_a), "write bin_a");

    // 1. File replaced AFTER early read finished, BEFORE take() (same byte size! caught via inode/mtime FileStamp!).
    {
        base_early::EarlyReader er;
        er.start(dir, fam);
        wait_until_idle(er);
        // Atomically replace with same-size bin_b before stage calls take().
        check(base_parts::write_file_atomic(kbc, bin_b), "replace kbc with same-size bin_b");
        auto got = er.take(fam, fp33, std::chrono::milliseconds(500));
        check(got.result == base_early::TakeResult::Replaced && !got.data.has_value(),
              "file replaced before take() MUST return Replaced (never stale bin_a!)");
    }

    // 2. File deleted after early read finished, before take() -> Replaced.
    {
        base_early::EarlyReader er;
        er.start(dir, fam);
        wait_until_idle(er);
        std::error_code ec;
        fs::remove(kbc, ec);
        auto got = er.take(fam, fp33, std::chrono::milliseconds(500));
        check(got.result == base_early::TakeResult::Replaced && !got.data.has_value(),
              "file deleted before take() MUST return Replaced");
    }

    // 3. File replaced MID-READ (between pre-stamp and post-stamp, returning to original file_id by take()
    //    to prove the mid-read guard catches transient/ABA replacement independently of take()'s final check).
    {
        check(base_parts::write_file_atomic(kbc, bin_a), "restore bin_a");
        auto calls = std::make_shared<std::atomic<int>>(0);
        base_early::Ops ops;
        ops.stamp = [calls](const fs::path& p) {
            auto st = base_parts::file_stamp(p);
            const int n = calls->fetch_add(1, std::memory_order_relaxed);
            if (n == 1) st.file_id += 1;  // transient mismatch on post-read stamp only
            return st;
        };
        base_early::EarlyReader er;
        er.start(dir, fam, std::move(ops));
        wait_until_idle(er);
        auto got = er.take(fam, fp33, std::chrono::milliseconds(500));
        check(got.result == base_early::TakeResult::Replaced && !got.data.has_value(),
              "file replaced mid-read MUST return Replaced");
    }

    // 4. Two fingerprints (33.x vs 1.0) & wrong family -> NoMatch.
    {
        base_early::EarlyReader er;
        er.start(dir, fam);
        wait_until_idle(er);
        auto wrong_fp = er.take(fam, fp10, std::chrono::milliseconds(500));
        check(wrong_fp.result == base_early::TakeResult::NoMatch && wrong_fp.fingerprint_mismatch && !wrong_fp.data.has_value(),
              "1.0 fingerprint rejects 33.x prefetched cache with fingerprint_mismatch");

        er.start(dir, fam);
        wait_until_idle(er);
        auto wrong_fam = er.take(std::string(64, 'f'), fp33, std::chrono::milliseconds(500));
        check(wrong_fam.result == base_early::TakeResult::NoMatch && !wrong_fam.fingerprint_mismatch && !wrong_fam.data.has_value(),
              "wrong family rejects prefetched cache without fingerprint_mismatch");
    }

    // 5. Corrupt / truncated / empty cache file -> Failed.
    for (const std::string& bad_bytes : {std::string(), bin_a.substr(0, 40), [&] {
                                             std::string f = bin_a;
                                             f[60] ^= 0x01;
                                             return f;
                                         }()}) {
        check(base_parts::write_file_atomic(kbc, bad_bytes), "write damaged kbc");
        base_early::EarlyReader er;
        er.start(dir, fam);
        wait_until_idle(er);
        auto got = er.take(fam, fp33, std::chrono::milliseconds(500));
        check(got.result == base_early::TakeResult::Failed && !got.data.has_value(),
              "corrupt/truncated/empty cache file MUST return Failed");
    }

    // 6. Concurrent start() / take() / discard() / cancel_and_wait() under TSan: zero std::terminate, zero races!
    {
        check(base_parts::write_file_atomic(kbc, bin_a), "restore bin_a for concurrent stress");
        base_early::EarlyReader er;
        std::atomic<bool> go{false};
        std::vector<std::thread> threads;
        for (int t = 0; t < 6; ++t) {
            threads.emplace_back([&, t]() {
                while (!go.load(std::memory_order_acquire)) std::this_thread::yield();
                for (int i = 0; i < 12; ++i) {
                    if (t % 3 == 0) er.start(dir, fam, {}, "server");
                    else if (t % 3 == 1) (void)er.take(fam, fp33, std::chrono::milliseconds(10));
                    else er.discard();
                }
            });
        }
        go.store(true, std::memory_order_release);
        for (auto& th : threads) th.join();
        er.cancel_and_wait(std::chrono::milliseconds(500));
        check(!er.active(), "concurrent EarlyReader lifecycle stress finished cleanly");
    }

    // 7. Per-side hint files in one shared folder (client and server never stomp each other).
    {
        const fs::path shared = root / "shared_sides";
        const std::string fam_cli = std::string(64, '1');
        const std::string fam_srv = std::string(64, '2');
        check(base_parts::write_file_atomic(shared / "cache" / (fam_cli.substr(0, 32) + ".kbc"),
                                            serialize_sample(fam_cli, fp33, std::string(64, 'a'), 101)),
              "write client kbc");
        check(base_parts::write_file_atomic(shared / "cache" / (fam_srv.substr(0, 32) + ".kbc"),
                                            serialize_sample(fam_srv, fp33, std::string(64, 'b'), 202)),
              "write server kbc");
        base_early::EarlyReader e_cli, e_srv;
        e_cli.start(shared, fam_cli, {}, "client");
        wait_until_idle(e_cli);
        e_cli.note_written(fam_cli);
        (void)e_cli.take(fam_cli, fp33);

        e_srv.start(shared, fam_srv, {}, "server");
        wait_until_idle(e_srv);
        e_srv.note_written(fam_srv);
        (void)e_srv.take(fam_srv, fp33);

        e_cli.start(shared, {}, {}, "client");
        wait_until_idle(e_cli);
        auto got_cli = e_cli.take(fam_cli, fp33);
        check(got_cli.result == base_early::TakeResult::Hit && got_cli.data->family == fam_cli,
              "client side hint hits client kbc after server wrote");

        e_srv.start(shared, {}, {}, "server");
        wait_until_idle(e_srv);
        auto got_srv = e_srv.take(fam_srv, fp33);
        check(got_srv.result == base_early::TakeResult::Hit && got_srv.data->family == fam_srv,
              "server side hint hits server kbc after client wrote");
    }

    // 8. Cooperative cancellation inside deserialize(): pre-cancelled flag aborts cleanly.
    {
        std::atomic<bool> cancel{true};
        base_parts::CacheData parsed;
        std::string why;
        check(!base_parts::deserialize(bin_a, &parsed, &why, &cancel) && why == "cancelled",
              "deserialize aborts immediately on cancel flag");
    }
}

void test_decode_progress_counter_tsan() {
    base_progress::Counter c;
    auto s0 = c.snapshot();
    check(!s0.active && s0.generation == 0 && s0.done == 0 && s0.total == 0 && s0.share() == 0.0 && s0.percent() == 0,
          "initial progress counter is idle at 0%");

    // Monotonicity & clamping guards.
    c.begin(1000);
    auto s1 = c.snapshot();
    check(s1.active && s1.generation == 1 && s1.done == 0 && s1.total == 1000 && s1.percent() == 0, "begin sets active");
    c.set_done(350);
    check(c.snapshot().done == 350 && c.snapshot().percent() == 35, "set_done advances to 35%");
    c.set_done(120);  // must NOT move backward!
    check(c.snapshot().done == 350, "progress counter is strictly monotonic");
    c.advance(5000);  // must NOT exceed total!
    check(c.snapshot().done == 1000 && c.snapshot().percent() == 100 && c.snapshot().share() == 1.0,
          "progress counter clamps done <= total");
    c.finish(true);
    check(!c.snapshot().active && c.snapshot().done == 1000 && c.snapshot().percent() == 100, "finish clears active");

    // RAII Scope: early exit without mark_complete() still clears active!
    {
        base_progress::Scope sc(c, 500);
        sc.set_done(200);
        check(c.snapshot().active && c.snapshot().done == 200, "scope active mid-decode");
    }
    auto sa = c.snapshot();
    check(!sa.active && sa.done == 200 && sa.total == 500, "scope early exit clears active without jumping to 100%");

    // RAII Scope: completed exit reaches 100% and clears active.
    {
        base_progress::Scope sc(c, 500);
        sc.set_done(200);
        sc.mark_complete();
    }
    auto sb = c.snapshot();
    check(!sb.active && sb.done == 500 && sb.total == 500 && sb.percent() == 100, "completed scope hits 100%");

    // Multi-thread TSan tear-free + monotonicity stress: 1 writer, 4 concurrent readers.
    c.reset();
    std::atomic<bool> stop{false};
    std::atomic<bool> bad{false};
    std::vector<std::thread> readers;
    for (int r = 0; r < 4; ++r) {
        readers.emplace_back([&]() {
            uint16_t last_gen = 0;
            uint32_t last_done = 0;
            while (!stop.load(std::memory_order_acquire)) {
                const auto snap = c.snapshot();
                if (snap.done > snap.total || snap.share() < 0.0 || snap.share() > 1.0 || snap.percent() > 100) {
                    bad.store(true, std::memory_order_release);
                    return;
                }
                if (snap.generation == last_gen && snap.done < last_done) {
                    bad.store(true, std::memory_order_release);
                    return;
                }
                if (snap.generation != last_gen) {
                    last_gen = snap.generation;
                    last_done = snap.done;
                } else {
                    last_done = snap.done;
                }
            }
        });
    }
    for (int gen = 0; gen < 12; ++gen) {
        const uint32_t total = static_cast<uint32_t>(500 + gen * 300);
        base_progress::Scope sc(c, total);
        for (uint32_t i = 0; i <= total; i += 17) sc.set_done(i);
        sc.mark_complete();
    }
    stop.store(true, std::memory_order_release);
    for (auto& t : readers) t.join();
    check(!bad.load(std::memory_order_acquire), "concurrent progress snapshots stayed tear-free and monotonic");
    check(!c.snapshot().active && c.snapshot().percent() == 100, "final progress state idle at 100%");

    // Live Model::fill() wiring under concurrent reader threads (TSan): reaches 100% and clears active.
    {
        struct EmptySource final : model::Source {
            const char* name() const override { return "empty"; }
            bool list(const std::string&, std::vector<KilnAssetKey>* out, std::string*) override { out->clear(); return true; }
            bool count(const model::Place&, size_t* n, std::string*) override { *n = 0; return true; }
            bool member(const model::Place&, const std::string&, json*, std::string* why) override { *why = "none"; return false; }
            std::string digest() override { return "empty-digest"; }
            std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const override { return {}; }
            bool touch(const KilnAssetKey&, const std::string&, std::string*) override { return true; }
            void release() override {}
        } src;
        map::RegMap rm;
        rm.side = "server";
        const Schema sc = generated_schema();
        model::Need need;
        need.all = true;

        base_progress::decode_progress().reset();
        std::atomic<bool> stop_m{false};
        std::atomic<bool> bad_m{false};
        std::thread reader([&]() {
            uint16_t last_gen = 0;
            uint32_t last_done = 0;
            while (!stop_m.load(std::memory_order_acquire)) {
                const auto snap = base_progress::decode_progress().snapshot();
                if (snap.done > snap.total || snap.share() < 0.0 || snap.share() > 1.0) {
                    bad_m.store(true, std::memory_order_release);
                    return;
                }
                if (snap.generation == last_gen && snap.done < last_done) {
                    bad_m.store(true, std::memory_order_release);
                    return;
                }
                last_gen = snap.generation;
                last_done = snap.done;
            }
        });
        model::Model m(src, rm, sc);
        BaseModel base;
        m.fill(need, &base);
        stop_m.store(true, std::memory_order_release);
        reader.join();
        check(!bad_m.load(std::memory_order_acquire), "Model::fill() progress snapshots stayed tear-free and monotonic");
        const auto end = base_progress::decode_progress().snapshot();
        check(!end.active && end.generation == 1 && end.total > 0 && end.done == end.total && end.percent() == 100,
              "Model::fill() finished global decode_progress at 100% idle");
    }
}

}  // namespace

int main() {
    const fs::path root = fs::temp_directory_path() / ("kiln-base-early-test-" + std::to_string(::getpid()));
    std::error_code ec;
    fs::remove_all(root, ec);
    fs::create_directories(root, ec);
    struct Rm {
        fs::path p;
        ~Rm() {
            std::error_code e;
            fs::remove_all(p, e);
        }
    } guard{root};

    try {
        test_early_happy_and_fallback(root);
        test_early_stage_first_and_timeout(root);
        test_early_shutdown_and_cancel(root);
        test_early_file_replaced_and_guards(root);
        test_decode_progress_counter_tsan();
        std::printf("registry-base-early-test: %d checks passed\n", g_checks.load());
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "registry-base-early-test FAIL: %s\n", e.what());
        return 1;
    }
}
