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

int main() {
    using ksf::startup_wait::text;
    // en-US, de-DE, es-ES, fr-FR, it-IT, ja-JP, ko-KR, pl-PL, pt-BR, ru-RU, zh-CN: the launcher's eleven
    const uint16_t launcher[] = {0x0409, 0x0407, 0x0c0a, 0x040c, 0x0410, 0x0411, 0x0412, 0x0415, 0x0416, 0x0419, 0x0804};
    std::set<std::string> titles, lines;
    for (const uint16_t id : launcher) {
        const auto t = text(id);
        const std::string title = t.title, line = t.line;
        check(!title.empty() && title.size() <= 255 && !line.empty() && line.size() <= 255, "length", title);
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
