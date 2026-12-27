// SPDX-License-Identifier: MIT
// Host test of ksf::prepass_guard (src/prepass_guard.h) with ASan/UBSan:
//  - idle fast path (0 ms wait)
//  - live prepass running when game starts through Steam without launcher -> cooperative stop & clean finish
//  - live prepass ignoring cooperative stop -> verified-identity terminate & mid-commit pending.json repair
//  - dead process holding stale "running" prepass.json + half-committed pending.json -> immediate repair (0 ms wait)
//  - partial working baseline (.bak.partial) cleanup
//  - bounded deadline timeout (start never waits without an end)
//  - symlink/unsafe path refusal in pending.json
//  - came_from_prepass matching & log line formatting
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>
#include <unistd.h>

#include "prepass_guard.h"

namespace fs = std::filesystem;

static int failures = 0;

static void check(bool ok, const char* what, const std::string& detail = {}) {
    if (!ok) {
        std::printf("FAIL %s %s\n", what, detail.c_str());
        ++failures;
    }
}

struct TempDir {
    fs::path path;
    explicit TempDir(const char* name) {
        static int seq = 0;
        path = fs::temp_directory_path() /
               ("kiln-prepass-guard-" + std::string(name) + "-" + std::to_string(getpid()) + "-" + std::to_string(++seq));
        std::error_code ec;
        fs::remove_all(path, ec);
        fs::create_directories(path / "kiln/state");
    }
    ~TempDir() {
        std::error_code ec;
        fs::remove_all(path, ec);
    }
};

static void write_file(const fs::path& p, const std::string& s) {
    fs::create_directories(p.parent_path());
    std::ofstream out(p, std::ios::binary | std::ios::trunc);
    out.write(s.data(), static_cast<std::streamsize>(s.size()));
}

static std::string read_file(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

int main() {
    using namespace ksf::prepass_guard;

    // 0. kiln: a "format" that is not a number (a hand edit, a damaged file) is no record, as format 2 is: never an
    // exception out of the core's boot (early_plugins::settle_prepass)
    {
        for (const char* text : {R"({"format":"1","status":"running"})", R"({"format":null,"status":"running"})",
                                 R"({"format":[1],"status":"running"})", R"({"format":{},"status":"running"})"}) {
            bool threw = false;
            std::optional<Record> r;
            try {
                r = parse_record(std::string_view{text});
            } catch (...) {
                threw = true;
            }
            check(!threw && !r, "a format that is not a number is no record, and throws nothing", text);
        }
        check(parse_record(std::string_view{R"({"format":1,"status":"running"})"}).has_value(), "format 1 is still read");
        check(!parse_record(std::string_view{R"({"format":2,"status":"running"})"}), "format 2 is still no record");
    }

    // 1. Idle fast path: lock free, no running record, no stage -> Idle with 0 ms wait.
    {
        TempDir d("idle");
        Ops ops;
        ops.try_acquire_lock = [] { return true; };
        ops.release_lock = [] {};
        ops.now_unix = [] { return int64_t(1798062400); };
        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::Idle && res.waited_ms == 0, "idle fast path");
    }

    // 2. Pass killed in the middle (dead process): prepass.lock is FREE, prepass.json still says "running",
    //    and .enshrouded.shroudforge-stage/pending.json has half-swapped kfc_resources + uncommitted extra .dat.
    {
        TempDir d("killed-mid-commit");
        write_file(d.path / "enshrouded.kfc", "orig-kfc");
        write_file(d.path / "enshrouded.kfc_resources", "HALF-WRITTEN-CORRUPT");
        write_file(d.path / "enshrouded_99.dat", "uncommitted-new-dat");
        write_file(d.path / "enshrouded.kfc_resources.bak.partial", "half-backup");
        const auto stage = d.path / ".enshrouded.shroudforge-stage";
        write_file(stage / "enshrouded.kfc.rollback", "orig-kfc");
        write_file(stage / "enshrouded.kfc_resources.rollback", "orig-resources");
        write_file(stage / "pending.json",
                   R"([["enshrouded.kfc_resources",true],["enshrouded_99.dat",false],["enshrouded.kfc",true]])");
        Record running;
        running.status = "running";
        running.pid = 42424;
        running.create_time = 999888777;
        running.started_at = 1798062300;
        running.target = "enshrouded";
        running.side = "client";
        write_file(d.path / kStateRel, serialize_record(running));

        bool terminated = false;
        Ops ops;
        ops.try_acquire_lock = [] { return true; };  // OS released lock when process died
        ops.release_lock = [] {};
        ops.terminate_verified = [&](uint32_t, uint64_t) {
            terminated = true;
            return true;
        };
        ops.now_unix = [] { return int64_t(1798062400); };

        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::RepairedDead, "killed: RepairedDead");
        check(res.waited_ms == 0 && !terminated, "killed: zero wait, no terminate called");
        check(res.repair.had_pending && res.repair.cleaned_stage && res.repair.cleaned_partial, "killed: all repaired");
        check(read_file(d.path / "enshrouded.kfc") == "orig-kfc", "killed: kfc intact");
        check(read_file(d.path / "enshrouded.kfc_resources") == "orig-resources", "killed: kfc_resources rolled back");
        check(!fs::exists(d.path / "enshrouded_99.dat"), "killed: uncommitted dat removed");
        check(!fs::exists(d.path / "enshrouded.kfc_resources.bak.partial"), "killed: partial backup removed");
        check(!fs::exists(stage), "killed: stage dir removed");
        const auto after = parse_record(read_file(d.path / kStateRel));
        check(after && after->status == "interrupted" && after->repaired, "killed: prepass.json updated to interrupted");
    }

    // 3. Steam start while pass runs: pass finishes cleanly within cooperative grace wait.
    {
        TempDir d("coop-finish");
        Record running;
        running.status = "running";
        running.pid = 5150;
        running.create_time = 111222333;
        running.started_at = 1798062350;
        running.target = "enshrouded";
        running.side = "client";
        write_file(d.path / kStateRel, serialize_record(running));

        int polls = 0;
        bool signaled = false;
        Ops ops;
        ops.cooperative_wait_ms = 500;
        ops.terminate_wait_ms = 500;
        ops.poll_step_ms = 50;
        ops.signal_stop = [&] { signaled = true; };
        ops.try_acquire_lock = [&] {
            ++polls;
            if (polls == 3) {
                // Verify prepass.stop was written before pass exited cleanly.
                check(fs::exists(d.path / kStopRel), "coop-finish: prepass.stop created");
                Record done = running;
                done.status = "done";
                done.applied = true;
                done.completed_at = 1798062360;
                done.assets_completed_at = 1798062360;
                done.took_ms = 10000;
                write_file(d.path / kStateRel, serialize_record(done));
                return true;
            }
            return false;
        };
        ops.release_lock = [] {};
        ops.sleep_ms = [](uint32_t) {};
        ops.now_unix = [] { return int64_t(1798062361); };

        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::FinishedBeforeStart && signaled && !res.terminated, "coop-finish: FinishedBeforeStart");
        check(!fs::exists(d.path / kStopRel), "coop-finish: prepass.stop cleaned up");
    }

    // 4. Steam start while pass is stuck in Lua: cooperative wait elapses -> verified terminate -> repair stage!
    {
        TempDir d("stuck-terminated");
        write_file(d.path / "enshrouded.kfc", "orig-kfc");
        write_file(d.path / "enshrouded.kfc_resources", "half-live");
        const auto stage = d.path / ".enshrouded.shroudforge-stage";
        write_file(stage / "enshrouded.kfc.rollback", "orig-kfc");
        write_file(stage / "enshrouded.kfc_resources.rollback", "orig-res");
        write_file(stage / "pending.json", R"([["enshrouded.kfc_resources",true],["enshrouded.kfc",true]])");
        Record running;
        running.status = "running";
        running.pid = 7777;
        running.create_time = 555666777;
        running.started_at = 1798062300;
        running.target = "enshrouded";
        running.side = "client";
        write_file(d.path / kStateRel, serialize_record(running));

        bool lock_released = false;
        uint32_t killed_pid = 0;
        uint64_t killed_ct = 0;
        Ops ops;
        ops.cooperative_wait_ms = 200;
        ops.terminate_wait_ms = 300;
        ops.poll_step_ms = 50;
        ops.try_acquire_lock = [&] { return lock_released; };
        ops.release_lock = [] {};
        ops.terminate_verified = [&](uint32_t pid, uint64_t ct) {
            killed_pid = pid;
            killed_ct = ct;
            lock_released = true;
            return true;
        };
        ops.sleep_ms = [](uint32_t) {};
        ops.now_unix = [] { return int64_t(1798062310); };

        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::StoppedRunning && res.terminated, "stuck: StoppedRunning + terminated");
        check(killed_pid == 7777 && killed_ct == 555666777, "stuck: verified pid and createTime passed");
        check(res.repair.had_pending && read_file(d.path / "enshrouded.kfc_resources") == "orig-res",
              "stuck: rolled back cleanly");
        check(!fs::exists(stage), "stuck: stage removed");
        const auto after = parse_record(read_file(d.path / kStateRel));
        check(after && after->status == "interrupted" && after->repaired, "stuck: state updated");
    }

    // 5. Bounded wait: lock never releases even after terminate attempt -> TimedOut (never hangs forever).
    {
        TempDir d("timeout");
        Record running;
        running.status = "running";
        running.pid = 8888;
        running.create_time = 12345;
        running.started_at = 1798062300;
        running.target = "enshrouded";
        write_file(d.path / kStateRel, serialize_record(running));

        Ops ops;
        ops.cooperative_wait_ms = 150;
        ops.terminate_wait_ms = 200;
        ops.poll_step_ms = 50;
        ops.try_acquire_lock = [] { return false; };
        ops.terminate_verified = [](uint32_t, uint64_t) { return false; };  // e.g. identity mismatch
        ops.sleep_ms = [](uint32_t) {};
        ops.now_unix = [] { return int64_t(1798062320); };

        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::TimedOut && res.waited_ms == 350, "timeout: bounded wait");
        check(fs::exists(d.path / kStopRel), "timeout: prepass.stop left in place for late wakeup");
    }

    // 6. Unsafe asset name in pending.json refused without mutating anything.
    {
        TempDir d("unsafe-pending");
        write_file(d.path / "important.txt", "keep");
        const auto stage = d.path / ".enshrouded.shroudforge-stage";
        write_file(stage / "pending.json", R"([["../important.txt",false]])");
        const auto rep = recover_stage(d.path, "enshrouded");
        check(!rep.ok, "unsafe pending name refused");
        check(read_file(d.path / "important.txt") == "keep", "unrelated file untouched");
    }

    // 7. came_from_prepass matching & log line formatting (DESIGN.md section 9).
    {
        Record done;
        done.status = "done";
        done.applied = true;
        done.target = "enshrouded";
        done.side = "client";
        done.completed_at = 1798062314;
        done.assets_completed_at = 1798062314;
        done.took_ms = 14200;
        done.mods = 8;
        const std::string rec_json = serialize_record(done);

        ksf::startup_pass::Pass reused;
        reused.kind = ksf::startup_pass::Kind::Reused;
        reused.completed_at = 1798062314;
        reused.status = "applied";
        reused.mods = 8;

        const auto hit = came_from_prepass(rec_json, reused, "enshrouded");
        check(hit.from_prepass && hit.mods == 8 && hit.took_ms == 14200, "came_from_prepass matched");
        const auto line = hit_line(hit);
        check(line.find("the pass was done before this start, 14 s") != std::string::npos, "hit_line wording", line);
        check(line.find("8 startup mods") != std::string::npos, "hit_line mods count", line);

        // Wrong target or different completedAt or Ran (not Reused) -> no hit.
        check(!came_from_prepass(rec_json, reused, "enshrouded_server").from_prepass, "wrong target: no hit");
        reused.completed_at = 1798062999;
        check(!came_from_prepass(rec_json, reused, "enshrouded").from_prepass, "newer pass: no hit");
        reused.completed_at = 1798062314;
        reused.kind = ksf::startup_pass::Kind::Ran;
        check(!came_from_prepass(rec_json, reused, "enshrouded").from_prepass, "ran in start: no hit");
    }

    // 8. Review regression: create_time == 0 or non-"running" record must NEVER call terminate_verified.
    {
        TempDir d("no-terminate-weak-record");
        Record done_rec;
        done_rec.status = "done";
        done_rec.pid = 7777;
        done_rec.create_time = 555666777;
        done_rec.target = "enshrouded";
        write_file(d.path / kStateRel, serialize_record(done_rec));

        bool terminated = false;
        Ops ops;
        ops.cooperative_wait_ms = 50;
        ops.terminate_wait_ms = 50;
        ops.poll_step_ms = 25;
        ops.try_acquire_lock = [] { return false; };
        ops.terminate_verified = [&](uint32_t, uint64_t) {
            terminated = true;
            return true;
        };
        ops.sleep_ms = [](uint32_t) {};
        ops.now_unix = [] { return int64_t(1798062500); };

        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::TimedOut && !terminated, "non-running record must not terminate");

        // Running record with create_time == 0 must also refuse terminate_verified.
        Record zero_ct;
        zero_ct.status = "running";
        zero_ct.pid = 7777;
        zero_ct.create_time = 0;
        zero_ct.target = "enshrouded";
        write_file(d.path / kStateRel, serialize_record(zero_ct));
        terminated = false;
        const auto res2 = settle(d.path, "enshrouded", ops);
        check(res2.kind == SettleKind::TimedOut && !terminated, "create_time == 0 must not terminate");
    }

    // 9. Review regression: shared client+server folder where dead client prepass left interrupted stage
    //    and server starts next -> must repair rec->target ("enshrouded") too.
    {
        TempDir d("shared-folder-other-stem");
        write_file(d.path / "enshrouded.kfc", "orig-client-kfc");
        write_file(d.path / "enshrouded.kfc_resources", "HALF-CLIENT-RES");
        const auto stage = d.path / ".enshrouded.shroudforge-stage";
        write_file(stage / "enshrouded.kfc.rollback", "orig-client-kfc");
        write_file(stage / "enshrouded.kfc_resources.rollback", "orig-client-res");
        write_file(stage / "pending.json", R"([["enshrouded.kfc_resources",true],["enshrouded.kfc",true]])");
        Record running;
        running.status = "running";
        running.pid = 9001;
        running.create_time = 424242;
        running.target = "enshrouded";
        running.side = "client";
        write_file(d.path / kStateRel, serialize_record(running));

        Ops ops;
        ops.try_acquire_lock = [] { return true; };
        ops.release_lock = [] {};
        ops.now_unix = [] { return int64_t(1798062600); };

        const auto res = settle(d.path, "enshrouded_server", ops);
        check(res.kind == SettleKind::RepairedDead, "shared folder: RepairedDead");
        check(read_file(d.path / "enshrouded.kfc_resources") == "orig-client-res",
              "shared folder: client stage repaired on server start");
        check(!fs::exists(stage), "shared folder: client stage removed");
    }

    // 10. Review regression: LockState::Unavailable (e.g. read-only folder) returns Idle with 0 ms wait when clean,
    //     and Error with 0 ms wait when an interrupted stage needs repair (never 8s TimedOut hang).
    {
        TempDir d("unavailable-clean");
        Ops ops;
        ops.cooperative_wait_ms = 500;
        ops.terminate_wait_ms = 500;
        ops.try_acquire_lock_state = [] { return LockState::Unavailable; };
        ops.sleep_ms = [](uint32_t) {};
        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::Idle && res.waited_ms == 0, "unavailable clean -> Idle, 0 ms wait");

        // Dirty stage present + Unavailable lock -> Error immediately, 0 ms wait.
        write_file(d.path / ".enshrouded.shroudforge-stage/pending.json", "[]");
        const auto res2 = settle(d.path, "enshrouded", ops);
        check(res2.kind == SettleKind::Error && res2.waited_ms == 0, "unavailable dirty -> Error, 0 ms wait");
    }

    // 11. Review regression: keep_lock = true retains prepass.lock on Idle/RepairedDead/StoppedRunning so a late
    //     kiln-prepass.exe cannot race in before reserve_writer().
    {
        TempDir d("keep-lock");
        bool released = false;
        Ops ops;
        ops.keep_lock = true;
        ops.try_acquire_lock_state = [] { return LockState::Acquired; };
        ops.release_lock = [&] { released = true; };
        const auto res = settle(d.path, "enshrouded", ops);
        check(res.kind == SettleKind::Idle && !released, "keep_lock retains lock on Idle");
    }

    if (failures) return 1;
    std::printf("sf prepass guard: all checks passed\n");
    return 0;
}
