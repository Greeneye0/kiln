// SPDX-License-Identifier: MIT
// Host test of ksf::pass_progress (src/pass_progress.h) with ASan/UBSan: counter updates (mod name, n of m),
// control-char sanitization, UTF-8 truncation, JSON line IPC round-trip, and thread safety.
#include <cstdio>
#include <string>
#include <thread>

#include "pass_progress.h"

static int failures = 0;

static void check(bool ok, const char* what, const std::string& detail = {}) {
    if (!ok) {
        std::printf("FAIL %s %s\n", what, detail.c_str());
        ++failures;
    }
}

int main() {
    using namespace ksf::pass_progress;

    {
        Counter c;
        auto s = c.read();
        check(!s.active && s.seq == 0 && s.current == 0 && s.total == 0, "initial state");

        c.begin("prepare");
        s = c.read();
        check(s.active && s.seq == 1 && s.stage == "prepare", "begin");

        c.update("mod", "alpha", "Alpha Stacker", 1, 3);
        s = c.read();
        check(s.active && s.seq == 2 && s.stage == "mod", "update 1 stage");
        check(s.mod_id == "alpha" && s.mod_name == "Alpha Stacker" && s.current == 1 && s.total == 3, "update 1 fields");

        // Blank display name falls back to mod_id; current clamped to total.
        c.update("mod", "beta-id", " \t\n ", 9, 3);
        s = c.read();
        check(s.mod_name == "beta-id" && s.current == 3 && s.total == 3, "blank fallback + clamp");

        // Control chars stripped and whitespace collapsed.
        c.update("mod", "gamma", "Line1\nLine2\r\t\x1b[31mRed", 2, 3);
        s = c.read();
        check(s.mod_name == "Line1 Line2 [31mRed", "control chars sanitized", s.mod_name);

        // Long UTF-8 string truncated cleanly on character boundary (multi-byte UTF-8: "é" is 2 bytes).
        std::string utf8_long;
        for (int i = 0; i < 100; ++i) utf8_long += "\xc3\xa9";  // 200 bytes
        c.update("mod", "utf8", utf8_long, 3, 3);
        s = c.read();
        check(s.mod_name.size() <= kMaxNameBytes && (s.mod_name.size() % 2) == 0, "utf8 truncation boundary",
              std::to_string(s.mod_name.size()));

        c.end();
        s = c.read();
        check(!s.active && s.stage == "done", "end");
    }

    {
        // JSON line round-trip for kiln-prepass.exe stdout IPC.
        Snapshot in;
        in.active = true;
        in.stage = "mod";
        in.mod_id = "forged-and-found";
        in.mod_name = "Forged & Found";
        in.current = 4;
        in.total = 14;
        const std::string line = to_json_line(in);
        const auto parsed = parse_json_line(line);
        check(parsed.has_value(), "json round-trip parsed", line);
        if (parsed) {
            check(parsed->stage == "mod" && parsed->mod_id == "forged-and-found" &&
                      parsed->mod_name == "Forged & Found" && parsed->current == 4 && parsed->total == 14,
                  "json round-trip values");
        }
        check(!parse_json_line("not json").has_value(), "bad json ignored");
        check(!parse_json_line(R"({"type":"result","ok":true})").has_value(), "non-progress json ignored");
    }

    {
        // Concurrent writer + reader (ASan/UBSan + mutex safety).
        Counter c;
        c.begin("prepare");
        std::thread writer([&] {
            for (uint32_t i = 1; i <= 500; ++i) c.update("mod", "m", "Mod " + std::to_string(i), i, 500);
            c.end();
        });
        uint64_t last_seq = 0;
        for (int i = 0; i < 500; ++i) {
            const auto s = c.read();
            check(s.seq >= last_seq, "monotonic seq");
            last_seq = s.seq;
        }
        writer.join();
        const auto final_s = c.read();
        check(!final_s.active && final_s.current == 500 && final_s.total == 500, "final concurrent state");
    }

    if (failures) return 1;
    std::printf("sf pass progress: all checks passed\n");
    return 0;
}
