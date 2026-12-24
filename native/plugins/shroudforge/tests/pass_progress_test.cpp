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

        // Control chars, Unicode line/paragraph separators, and UTF-8 bidi overrides stripped; whitespace collapsed.
        c.update("mod", "gamma", "Line1\nLine2\r\t\x1b[31mRed\xe2\x80\xaeSpoof\xe2\x80\xa8Next\xe2\x80\xa9" "End", 2, 3);
        s = c.read();
        check(s.mod_name == "Line1 Line2 [31mRedSpoof Next End", "control, line-sep and bidi chars sanitized", s.mod_name);

        // Long UTF-8 string truncated cleanly on character boundary (multi-byte UTF-8: "é" is 2 bytes).
        std::string utf8_long;
        for (int i = 0; i < 100; ++i) utf8_long += "\xc3\xa9";  // 200 bytes
        c.update("mod", "utf8", utf8_long, 3, 3);
        s = c.read();
        check(s.mod_name.size() <= kMaxNameBytes && (s.mod_name.size() % 2) == 0, "utf8 truncation boundary",
              std::to_string(s.mod_name.size()));
        const std::string formatted_long = format_line(s);
        check(formatted_long.size() <= 255 && formatted_long.find(", 3 of 3") != std::string::npos,
              "long utf8 formatted line fits 255 bytes with count", formatted_long);

        // Long ASCII mod name in Win32 window keeps ", 3 of 14" within the 60-col window width (never clipped off by DT_END_ELLIPSIS).
        c.update("mod", "long-ascii", std::string(140, 'A'), 3, 14);
        s = c.read();
        const std::string long_win = format_window_line(0x0409, s);
        check(long_win.size() <= 64 && long_win.find(", 3 of 14") != std::string::npos,
              "long name in window preserves count within panel width", long_win);

        // Right-to-left Arabic mod name gets LRM isolation in the Win32 window so ", 3 of 14" never reorders,
        // while the canonical English line stays clean for logs and progress.json.
        c.update("mod", "ar", "تعديل النار", 3, 14);
        s = c.read();
        check(format_line(s) == "Preparing the game's files: تعديل النار, 3 of 14", "canonical Arabic line", format_line(s));
        check(format_window_line(0x0409, s) == "Preparing the game's files: تعديل النار\xe2\x80\x8e, 3 of 14",
              "window Arabic line isolates RTL with LRM", format_window_line(0x0409, s));

        // Non-Latin scripts (Japanese, Cyrillic, Arabic) survive intact and format cleanly.
        c.update("mod", "jp", "炎の鍛冶場、拡張", 3, 14);
        s = c.read();
        check(format_line(s) == "Preparing the game's files: 炎の鍛冶場、拡張, 3 of 14", "canonical line non-Latin",
              format_line(s));
        check(format_window_line(0x0407, s) == "Spieldateien werden vorbereitet: 炎の鍛冶場、拡張, 3 von 14",
              "de window line", format_window_line(0x0407, s));
        check(format_window_line(0x0411, s) == "ゲームのファイルを準備中: 炎の鍛冶場、拡張、14 中 3",
              "ja window line", format_window_line(0x0411, s));
        check(format_window_line(0x0804, s) == "正在准备游戏文件：炎の鍛冶場、拡張，3/14",
              "zh-CN window line", format_window_line(0x0804, s));

        // Commit & prepare lines in all 11 languages.
        const uint16_t langs[] = {0x0409, 0x0407, 0x0c0a, 0x040c, 0x0410, 0x0411, 0x0412, 0x0415, 0x0416, 0x0419, 0x0804};
        Snapshot commit_s;
        commit_s.active = true;
        commit_s.stage = "commit";
        check(format_line(commit_s) == "Preparing the game's files: writing game data", "canonical commit line");
        for (uint16_t id : langs) {
            const std::string ml = format_window_line(id, s);
            const std::string cl = format_window_line(id, commit_s);
            check(!ml.empty() && ml.size() <= 255 && !cl.empty() && cl.size() <= 255, "11-lang lengths");
        }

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
