// SPDX-License-Identifier: MIT
// Host test of what kiln-shroudforge says when ShroudForge's mods loop stops (src/update_failure.h): which call failed,
// KfcRuntimeTick or shroudforge_update, and how, a fault (its exception code, the access, the module and offset of the
// address) or shroudforge_update returning false. tests/test-update-failure.sh builds and runs it.
//
// KR-4HAR (2026-12-19, Kiln 0.2.0-dev.33.17, bundled ShroudForge 1.8.5): kiln.log said only "ShroudForge's runtime update
// failed: its Lua runtime stops (Kiln runs on)" at turn 582, and shroudforge.json "shroudforge_update failed (see
// ShroudForge's log)", while ShroudForge's log had no line about it. Neither said which of the two calls failed, nor how.
#include <cstdio>
#include <string>

#include "update_failure.h"

static int failures = 0;

static void check(bool ok, const char* what, const std::string& detail = {}) {
    if (!ok) {
        std::printf("FAIL %s: %s\n", what, detail.c_str());
        ++failures;
    }
}

static bool has(const std::string& s, const std::string& part) { return s.find(part) != std::string::npos; }

using namespace ksf::update_failure;

int main() {
    // An access violation inside kfc-runtime.dll's tick: the code, its name, the access and where.
    {
        Fault fault;
        fault.code = 0xC0000005;
        fault.address = 0x7FFC12345678;
        fault.params = 2;
        fault.info[0] = 0;  // read
        fault.info[1] = 0x10;
        const Where where{"kfc-runtime.dll", 0x1A2B3C};
        const std::string d = describe(fault, where);
        check(d == "exception 0xC0000005 (access violation: read of 0x10) at kfc-runtime.dll+0x1A2B3C", "tick fault words", d);

        Failure f;
        f.call = Call::tick;
        f.how = How::fault;
        f.fault = fault;
        f.where = where;
        f.turn = 583;
        f.seconds = 16.5;
        const std::string line = explain(f);
        check(has(line, "KfcRuntimeTick") && has(line, "kfc-runtime.dll+0x1A2B3C") && has(line, "turn 583") &&
                  has(line, "16.5 s after the runtime started"),
              "tick line", line);
        check(!has(line, "shroudforge_update"), "a tick fault does not name the update", line);
        const std::string why = reason(f);
        check(why == "KfcRuntimeTick faulted: exception 0xC0000005 (access violation: read of 0x10) at kfc-runtime.dll+0x1A2B3C",
              "tick reason", why);
        check(std::string(call_name(f.call)) == "KfcRuntimeTick" && std::string(how_name(f.how)) == "fault", "tick names");
    }

    // A fault inside shroudforge_update, in a native mod's DLL (a call a Lua mod made during the update), with the step
    // the runtime was in.
    {
        Failure f;
        f.call = Call::update;
        f.how = How::fault;
        f.fault.code = 0xC0000005;
        f.fault.address = 0x180001234;
        f.fault.params = 2;
        f.fault.info[0] = 1;  // write
        f.fault.info[1] = 0;
        f.where = {"flameborn_skills_native.dll", 0x1234};
        f.step = "mod flameborn-skills: on_update";
        f.turn = 1;
        f.seconds = 0.016;
        const std::string line = explain(f);
        check(has(line, "shroudforge_update (ShroudForge's runtime, shroudforge-runtime.dll) faulted: exception 0xC0000005 "
                        "(access violation: write of 0x0) at flameborn_skills_native.dll+0x1234"),
              "update fault line", line);
        check(has(line, "its update was in: mod flameborn-skills: on_update"), "the step", line);
        check(has(line, "turn 1, 0.0 s after"), "turn and time", line);
        check(reason(f) == "shroudforge_update faulted: exception 0xC0000005 (access violation: write of 0x0) at "
                           "flameborn_skills_native.dll+0x1234 (in: mod flameborn-skills: on_update)",
              "update fault reason", reason(f));
    }

    // shroudforge_update returned false: a ShroudForge runtime does that when it caught a Rust panic in its update.
    {
        Failure f;
        f.call = Call::update;
        f.how = How::returned_false;
        f.turn = 582;
        f.seconds = 16.4;
        const std::string line = explain(f);
        check(has(line, "shroudforge_update (ShroudForge's runtime, shroudforge-runtime.dll) returned false") &&
                  has(line, "Rust panic"),
              "false line", line);
        check(!has(line, "exception 0x"), "no exception for a false return", line);
        check(reason(f) == "shroudforge_update returned false (a Rust panic in ShroudForge's update: see ShroudForge's log)",
              "false reason", reason(f));
        check(std::string(how_name(f.how)) == "returned false", "false name");
        f.step = "loaded resource indexes";
        check(has(explain(f), "its update was in: loaded resource indexes"), "false with a step", explain(f));
        check(has(reason(f), "(in: loaded resource indexes)"), "false reason with a step", reason(f));
    }

    // Exception names, and the ones without one; an address in no module.
    {
        check(std::string(exception_name(0xC00000FD)) == "stack overflow", "stack overflow");
        check(std::string(exception_name(0xC0000094)) == "integer division by zero", "division");
        check(std::string(exception_name(0xE06D7363)) == "C++ exception", "C++");
        check(exception_name(0x12345678) == nullptr, "unknown code has no name");
        Fault fault;
        fault.code = 0x12345678;
        fault.address = 0xDEAD0000;
        const std::string d = describe(fault, Where{});
        check(d == "exception 0x12345678 at 0xDEAD0000 (in no module)", "unknown code, no module", d);
        // an access violation record without its two parameters says no access
        fault.code = 0xC0000005;
        fault.params = 0;
        check(describe(fault, Where{"x.dll", 0}) == "exception 0xC0000005 (access violation) at x.dll+0x0", "no params",
              describe(fault, Where{"x.dll", 0}));
        fault.params = 2;
        fault.info[0] = 8;
        fault.info[1] = 0x7FF600001000;
        check(has(describe(fault, Where{"x.dll", 0}), "(access violation: execute of 0x7FF600001000)"), "execute",
              describe(fault, Where{"x.dll", 0}));
    }

    // The step comes from the runtime: no control characters or line breaks reach kiln.log, and it is bounded.
    {
        check(clean_step("mod a\r\nb\tc") == "mod a b c", "control characters", clean_step("mod a\r\nb\tc"));
        const std::string long_step(500, 'x');
        check(clean_step(long_step).size() <= 160, "bounded", std::to_string(clean_step(long_step).size()));
        check(clean_step("  ").empty(), "blank is empty", clean_step("  "));
        // cut at a whole character: two- and three-byte characters, with the cut inside one and after one
        for (const std::string& unit : {std::string("\xC3\xA4"), std::string("\xE4\xB8\xAD"), std::string("a\xE4\xB8\xAD")}) {
            std::string many;
            while (many.size() < 400) many += unit;
            const std::string cut = clean_step(many);
            const std::string body = cut.substr(0, cut.size() - 3);
            check(cut.size() <= 160 && cut.size() >= 150 && cut.compare(cut.size() - 3, 3, "...") == 0, "multibyte cut bounded",
                  cut);
            // the text before "..." is the step's own start, and ends between two characters
            const auto next = static_cast<unsigned char>(many[body.size()]);
            const auto last = static_cast<unsigned char>(body.back());
            check(many.compare(0, body.size(), body) == 0 && (next & 0xC0) != 0x80 && last < 0xC0,
                  "multibyte cut on a whole character", std::to_string(body.size()));
        }
    }

    if (failures) {
        std::printf("%d failure(s)\n", failures);
        return 1;
    }
    std::printf("PASS update_failure\n");
    return 0;
}
