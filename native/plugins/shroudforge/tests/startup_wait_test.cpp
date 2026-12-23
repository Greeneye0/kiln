// SPDX-License-Identifier: MIT
// Host test of what Kiln's progress window says while ShroudForge's startup preparation runs (src/startup_wait.h): each of
// the launcher's languages by Windows' LANGID, English for the rest, and every text whole UTF-8 within the 255 bytes
// kiln.progress copies. tests/test-startup-wait.sh builds and runs it.
#include <cstdio>
#include <set>
#include <string>

#include "startup_wait.h"

static int failures = 0;

static void check(bool ok, const char* what, const std::string& detail = {}) {
    if (!ok) {
        ++failures;
        std::printf("FAIL %s %s\n", what, detail.c_str());
    }
}

// Display columns of a valid UTF-8 string (CJK/fullwidth = 2, others = 1; -1 on invalid UTF-8).
// The progress panel's text area is 484 px (services/progress.cpp: 520 - 2*18) at 16 px title / 13 px line.
static int display_cols(const std::string& s) {
    int cols = 0;
    size_t i = 0;
    while (i < s.size()) {
        const unsigned char b = static_cast<unsigned char>(s[i]);
        uint32_t cp = 0;
        size_t n = 0;
        if (b < 0x80) { cp = b; n = 1; }
        else if ((b & 0xe0) == 0xc0) { cp = b & 0x1f; n = 2; }
        else if ((b & 0xf0) == 0xe0) { cp = b & 0x0f; n = 3; }
        else if ((b & 0xf8) == 0xf0) { cp = b & 0x07; n = 4; }
        else return -1;
        if (i + n > s.size()) return -1;
        for (size_t k = 1; k < n; ++k) {
            const unsigned char c = static_cast<unsigned char>(s[i + k]);
            if ((c & 0xc0) != 0x80) return -1;
            cp = (cp << 6) | (c & 0x3f);
        }
        if ((n == 2 && cp < 0x80) || (n == 3 && cp < 0x800) || (n == 4 && (cp < 0x10000 || cp > 0x10ffff))
            || (cp >= 0xd800 && cp <= 0xdfff)) return -1;
        const bool wide = (cp >= 0x1100 && cp <= 0x115f) || (cp >= 0x2e80 && cp <= 0xa4cf)
            || (cp >= 0xac00 && cp <= 0xd7a3) || (cp >= 0xf900 && cp <= 0xfaff)
            || (cp >= 0xfe10 && cp <= 0xfe6f) || (cp >= 0xff00 && cp <= 0xff60)
            || (cp >= 0xffe0 && cp <= 0xffe6) || (cp >= 0x20000 && cp <= 0x3fffd);
        cols += wide ? 2 : 1;
        i += n;
    }
    return cols;
}

int main() {
    using ksf::startup_wait::text;
    // en-US, de-DE, es-ES, fr-FR, it-IT, ja-JP, ko-KR, pl-PL, pt-BR, ru-RU, zh-CN: the launcher's eleven
    const uint16_t launcher[] = {0x0409, 0x0407, 0x0c0a, 0x040c, 0x0410, 0x0411, 0x0412, 0x0415, 0x0416, 0x0419, 0x0804};
    std::set<std::string> titles, lines;
    for (const uint16_t id : launcher) {
        const auto t = text(id);
        const std::string title = t.title, line = t.line;
        check(!title.empty() && title.size() <= 255 && !line.empty() && line.size() <= 255, "length", title);
        const int tc = display_cols(title), lc = display_cols(line);
        check(tc > 0 && tc <= 40, "title width", title + " (" + std::to_string(tc) + ")");
        check(lc > 0 && lc <= 60, "line width", line + " (" + std::to_string(lc) + ")");
        check(title.find("ShroudForge") != std::string::npos, "the title names ShroudForge", title);
        titles.insert(title);
        lines.insert(line);
    }
    check(titles.size() == 11 && lines.size() == 11, "eleven languages, none left in another's words");
    const std::string english = text(0x0409).title;
    check(english == "Preparing your ShroudForge mods", "en", english);
    check(text(0x0809).title == english && text(0x041d).title == english && text(0).title == english, "others: English");
    check(std::string(text(0x0c07).title) == text(0x0407).title, "de-AT is German");
    check(std::string(text(0x0404).title) == text(0x0804).title, "zh-TW gets the Chinese Kiln has");
    check(std::string(text(0x0816).title) == text(0x0416).title, "pt-PT gets the Portuguese Kiln has");
    if (failures) return 1;
    std::printf("ok: the startup wait's words\n");
    return 0;
}
