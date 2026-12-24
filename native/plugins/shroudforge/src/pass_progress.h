// SPDX-License-Identifier: MIT
// kiln-shroudforge: live progress counter for ShroudForge's startup asset pass (mod name, n of m).
// Other code in Kiln (the startup progress window, 1.0's start view, and kiln-prepass.exe's stdout IPC) reads this
// counter while the pass runs. Pure C++20 without Windows headers so tests/test-pass-progress.sh builds and checks it
// on Linux with ASan/UBSan.
#pragma once
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

namespace ksf::pass_progress {

constexpr size_t kMaxNameBytes = 160;

// Clean a UTF-8 label for single-line progress reporting: replace control characters with spaces, strip UTF-8 bidi
// override/isolate formatting controls (so a mod name in any script cannot visually scramble ", 3 of 14"), collapse
// runs of ASCII whitespace, and cut to kMaxNameBytes on a UTF-8 character boundary.
inline std::string clean_label(std::string_view raw) {
    std::string out;
    out.reserve(raw.size() < kMaxNameBytes ? raw.size() : kMaxNameBytes);
    bool last_space = true;
    for (size_t i = 0; i < raw.size();) {
        const unsigned char c = static_cast<unsigned char>(raw[i]);
        // Strip UTF-8 bidi control sequences: U+061C (D8 9C), U+200E..U+200F (E2 80 8E..8F),
        // U+202A..U+202E (E2 80 AA..AE), U+2066..U+2069 (E2 81 A6..A9).
        if (c == 0xD8 && i + 1 < raw.size() && static_cast<unsigned char>(raw[i + 1]) == 0x9C) {
            i += 2;
            continue;
        }
        if (c == 0xE2 && i + 2 < raw.size()) {
            const unsigned char b1 = static_cast<unsigned char>(raw[i + 1]);
            const unsigned char b2 = static_cast<unsigned char>(raw[i + 2]);
            if ((b1 == 0x80 && ((b2 >= 0x8E && b2 <= 0x8F) || (b2 >= 0xAA && b2 <= 0xAE))) ||
                (b1 == 0x81 && (b2 >= 0xA6 && b2 <= 0xA9))) {
                i += 3;
                continue;
            }
            // Replace Unicode Line/Paragraph Separator U+2028..U+2029 (E2 80 A8..A9) with space.
            if (b1 == 0x80 && (b2 == 0xA8 || b2 == 0xA9)) {
                if (!last_space) {
                    out.push_back(' ');
                    last_space = true;
                }
                i += 3;
                continue;
            }
        }
        // Strip C1 control characters U+0080..U+009F (C2 80..9F).
        if (c == 0xC2 && i + 1 < raw.size()) {
            const unsigned char b1 = static_cast<unsigned char>(raw[i + 1]);
            if (b1 >= 0x80 && b1 <= 0x9F) {
                if (!last_space) {
                    out.push_back(' ');
                    last_space = true;
                }
                i += 2;
                continue;
            }
        }
        ++i;
        if (c < 0x20 || c == 0x7f) {
            if (!last_space) {
                out.push_back(' ');
                last_space = true;
            }
            continue;
        }
        if (c == ' ') {
            if (!last_space) {
                out.push_back(' ');
                last_space = true;
            }
            continue;
        }
        out.push_back(static_cast<char>(c));
        last_space = false;
    }
    while (!out.empty() && out.back() == ' ') out.pop_back();
    if (out.size() > kMaxNameBytes) {
        size_t cut = kMaxNameBytes;
        while (cut > 0 && (static_cast<unsigned char>(out[cut]) & 0xC0) == 0x80) --cut;
        out.resize(cut);
        while (!out.empty() && out.back() == ' ') out.pop_back();
    }
    return out;
}

struct Snapshot {
    bool active = false;
    uint64_t seq = 0;       // monotonically incremented on every begin/update/end
    std::string stage;      // "prepare", "mod", "commit", "done"
    std::string mod_id;     // current mod's manifest id (stage "mod")
    std::string mod_name;   // display name (falls back to mod_id when blank)
    uint32_t current = 0;   // n (1-based during "mod")
    uint32_t total = 0;     // m (total runnable startup mods)
};

class Counter {
    mutable std::mutex mu_;
    Snapshot state_;

public:
    void begin(std::string_view stage = "prepare") {
        std::lock_guard lock(mu_);
        state_.active = true;
        ++state_.seq;
        state_.stage = clean_label(stage.empty() ? std::string_view("prepare") : stage);
        state_.mod_id.clear();
        state_.mod_name.clear();
        state_.current = 0;
        state_.total = 0;
    }

    void update(std::string_view stage, std::string_view mod_id, std::string_view mod_name, uint32_t current,
                uint32_t total) {
        std::lock_guard lock(mu_);
        state_.active = true;
        ++state_.seq;
        state_.stage = clean_label(stage);
        state_.mod_id = clean_label(mod_id);
        state_.mod_name = clean_label(mod_name);
        if (state_.mod_name.empty()) state_.mod_name = state_.mod_id;
        state_.current = total > 0 && current > total ? total : current;
        state_.total = total;
    }

    void end() {
        std::lock_guard lock(mu_);
        state_.active = false;
        ++state_.seq;
        state_.stage = "done";
    }

    Snapshot read() const {
        std::lock_guard lock(mu_);
        return state_;
    }

    bool active() const {
        std::lock_guard lock(mu_);
        return state_.active;
    }
};

// Process-wide counter updated by kiln-shroudforge during shroudforge_prepare_startup and readable by other code.
inline Counter& current() {
    static Counter counter;
    return counter;
}

// Canonical English single-line status for progress.json and kiln.log (understood by both 1.0 and older 33.x
// launchers, and printed on dedicated servers without a window).
inline std::string format_line(const Snapshot& s) {
    if (s.stage == "mod" && s.total > 0) {
        const std::string label = s.mod_name.empty() ? s.mod_id : s.mod_name;
        if (!label.empty()) {
            return "Preparing the game's files: " + label + ", " + std::to_string(s.current) + " of " +
                   std::to_string(s.total);
        }
        return "Preparing the game's files: " + std::to_string(s.current) + " of " + std::to_string(s.total);
    }
    if (s.stage == "commit") return "Preparing the game's files: writing game data";
    return "Preparing the game's files";
}

namespace detail {

inline bool decode_cp(std::string_view s, size_t& i, uint32_t& cp) {
    const unsigned char b = static_cast<unsigned char>(s[i]);
    if (b < 0x80) {
        cp = b;
        ++i;
        return true;
    }
    size_t n = 0;
    if ((b & 0xE0) == 0xC0) { cp = b & 0x1F; n = 2; }
    else if ((b & 0xF0) == 0xE0) { cp = b & 0x0F; n = 3; }
    else if ((b & 0xF8) == 0xF0) { cp = b & 0x07; n = 4; }
    else { ++i; cp = 0xFFFD; return false; }
    if (i + n > s.size()) { i = s.size(); cp = 0xFFFD; return false; }
    for (size_t k = 1; k < n; ++k) {
        const unsigned char c = static_cast<unsigned char>(s[i + k]);
        if ((c & 0xC0) != 0x80) { ++i; cp = 0xFFFD; return false; }
        cp = (cp << 6) | (c & 0x3F);
    }
    i += n;
    return true;
}

inline int cp_cols(uint32_t cp) {
    const bool wide = (cp >= 0x1100 && cp <= 0x115F) || (cp >= 0x2E80 && cp <= 0xA4CF) ||
                      (cp >= 0xAC00 && cp <= 0xD7A3) || (cp >= 0xF900 && cp <= 0xFAFF) ||
                      (cp >= 0xFE10 && cp <= 0xFE6F) || (cp >= 0xFF00 && cp <= 0xFF60) ||
                      (cp >= 0xFFE0 && cp <= 0xFFE6) || (cp >= 0x20000 && cp <= 0x3FFFD);
    return wide ? 2 : 1;
}

inline int display_cols(std::string_view s) {
    int cols = 0;
    for (size_t i = 0; i < s.size();) {
        uint32_t cp = 0;
        decode_cp(s, i, cp);
        cols += cp_cols(cp);
    }
    return cols;
}

inline bool contains_rtl(std::string_view s) {
    for (size_t i = 0; i < s.size();) {
        uint32_t cp = 0;
        decode_cp(s, i, cp);
        if ((cp >= 0x0590 && cp <= 0x08FF) || (cp >= 0xFB1D && cp <= 0xFDFF) || (cp >= 0xFE70 && cp <= 0xFEFF))
            return true;
    }
    return false;
}

// Clip a label to max_cols display columns on a UTF-8 boundary, appending "..." when shortened so a long mod name
// never pushes ", 3 of 14" past the Win32 progress window's DT_END_ELLIPSIS edge.
inline std::string clip_cols(std::string_view s, int max_cols) {
    if (display_cols(s) <= max_cols) return std::string(s);
    if (max_cols <= 3) return {};
    const int keep = max_cols - 3;
    int cols = 0;
    size_t end = 0;
    for (size_t i = 0; i < s.size();) {
        const size_t prev = i;
        uint32_t cp = 0;
        decode_cp(s, i, cp);
        const int w = cp_cols(cp);
        if (cols + w > keep) break;
        cols += w;
        end = i;
        (void)prev;
    }
    std::string out(s.substr(0, end));
    while (!out.empty() && out.back() == ' ') out.pop_back();
    out += "...";
    return out;
}

}  // namespace detail

// Localized single-line status for Kiln's Win32 startup progress window (kiln.progress) in all 11 launcher languages
// by Windows LANGID (low 10 bits = primary language). Fits within kiln.progress's 255-byte limit and 60-col panel.
inline std::string format_window_line(uint16_t langid, const Snapshot& s) {
    constexpr int kMaxWindowCols = 60;
    const std::string label = s.mod_name.empty() ? s.mod_id : s.mod_name;
    const std::string cur = std::to_string(s.current);
    const std::string tot = std::to_string(s.total);
    const uint16_t primary = langid & 0x3ffu;
    if (s.stage == "mod" && s.total > 0) {
        auto fmt = [&](const char* head, const char* sep, const char* count) {
            if (label.empty()) return std::string(head) + count;
            const int fixed_cols = detail::display_cols(head) + detail::display_cols(sep) + detail::display_cols(count);
            const int budget = kMaxWindowCols - fixed_cols;
            std::string shown = budget > 3 ? detail::clip_cols(label, budget) : std::string{};
            if (shown.empty()) return std::string(head) + count;
            // Append LRM (U+200E) after an RTL mod name so Win32 GDI bidi ordering keeps ", 3 of 14" on the right.
            const char* lrm = detail::contains_rtl(shown) ? "\xe2\x80\x8e" : "";
            return std::string(head) + shown + lrm + sep + count;
        };
        switch (primary) {
            case 0x07: return fmt("Spieldateien werden vorbereitet: ", ", ", (cur + " von " + tot).c_str());
            case 0x0a: return fmt("Preparando los archivos del juego: ", ", ", (cur + " de " + tot).c_str());
            case 0x0c: return fmt("Préparation des fichiers du jeu : ", ", ", (cur + " sur " + tot).c_str());
            case 0x10: return fmt("Preparazione dei file di gioco: ", ", ", (cur + " di " + tot).c_str());
            case 0x11: return fmt("ゲームのファイルを準備中: ", "、", (tot + " 中 " + cur).c_str());
            case 0x12: return fmt("게임 파일을 준비하는 중: ", ", ", (cur + "/" + tot).c_str());
            case 0x15: return fmt("Przygotowywanie plików gry: ", ", ", (cur + " z " + tot).c_str());
            case 0x16: return fmt("Preparando os arquivos do jogo: ", ", ", (cur + " de " + tot).c_str());
            case 0x19: return fmt("Подготовка файлов игры: ", ", ", (cur + " из " + tot).c_str());
            case 0x04: return fmt("正在准备游戏文件：", "，", (cur + "/" + tot).c_str());
            default: return fmt("Preparing the game's files: ", ", ", (cur + " of " + tot).c_str());
        }
    }
    if (s.stage == "commit") {
        switch (primary) {
            case 0x07: return "Spieldateien werden vorbereitet: Spieldaten werden geschrieben";
            case 0x0a: return "Preparando los archivos del juego: escribiendo los datos del juego";
            case 0x0c: return "Préparation des fichiers du jeu : écriture des données du jeu";
            case 0x10: return "Preparazione dei file di gioco: scrittura dei dati di gioco";
            case 0x11: return "ゲームのファイルを準備中: ゲームデータを書き込み中";
            case 0x12: return "게임 파일을 준비하는 중: 게임 데이터 쓰는 중";
            case 0x15: return "Przygotowywanie plików gry: zapisywanie danych gry";
            case 0x16: return "Preparando os arquivos do jogo: gravando os dados do jogo";
            case 0x19: return "Подготовка файлов игры: запись данных игры";
            case 0x04: return "正在准备游戏文件：写入游戏数据";
            default: return "Preparing the game's files: writing game data";
        }
    }
    switch (primary) {
        case 0x07: return "Spieldateien werden vorbereitet";
        case 0x0a: return "Preparando los archivos del juego";
        case 0x0c: return "Préparation des fichiers du jeu";
        case 0x10: return "Preparazione dei file di gioco";
        case 0x11: return "ゲームのファイルを準備中";
        case 0x12: return "게임 파일을 준비하는 중";
        case 0x15: return "Przygotowywanie plików gry";
        case 0x16: return "Preparando os arquivos do jogo";
        case 0x19: return "Подготовка файлов игры";
        case 0x04: return "正在准备游戏文件";
        default: return "Preparing the game's files";
    }
}

// Machine-readable single-line JSON for kiln-prepass.exe stdout -> kiln-manage::prepass IPC.
inline std::string to_json_line(const Snapshot& s) {
    nlohmann::json j = {
        {"type", "progress"},
        {"stage", s.stage},
        {"modId", s.mod_id},
        {"modName", s.mod_name},
        {"current", s.current},
        {"total", s.total},
    };
    return j.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
}

inline std::optional<Snapshot> parse_json_line(std::string_view line) {
    const auto doc = nlohmann::json::parse(line.begin(), line.end(), nullptr, false);
    if (doc.is_discarded() || !doc.is_object()) return std::nullopt;
    const auto type = doc.find("type");
    if (type == doc.end() || !type->is_string() || type->get<std::string>() != "progress") return std::nullopt;
    Snapshot s;
    s.active = true;
    if (const auto it = doc.find("stage"); it != doc.end() && it->is_string()) s.stage = clean_label(it->get<std::string>());
    if (const auto it = doc.find("modId"); it != doc.end() && it->is_string()) s.mod_id = clean_label(it->get<std::string>());
    if (const auto it = doc.find("modName"); it != doc.end() && it->is_string())
        s.mod_name = clean_label(it->get<std::string>());
    if (s.mod_name.empty()) s.mod_name = s.mod_id;
    if (const auto it = doc.find("current"); it != doc.end() && it->is_number_unsigned())
        s.current = static_cast<uint32_t>(it->get<uint64_t>());
    if (const auto it = doc.find("total"); it != doc.end() && it->is_number_unsigned())
        s.total = static_cast<uint32_t>(it->get<uint64_t>());
    if (s.total > 0 && s.current > s.total) s.current = s.total;
    return s;
}

}  // namespace ksf::pass_progress
