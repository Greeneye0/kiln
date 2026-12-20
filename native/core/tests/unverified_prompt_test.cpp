// SPDX-License-Identifier: MIT
// Host test of Kiln's question on a game build it has not verified (src/unverified_prompt.h, shown by boot.cpp
// ask_unverified_build): the owner's question as written, then what No does to a modded world and where a backup is
// (0.2.0-dev.32.8, idle-dataloss), and Yes as the default answer (0.2.0-dev.32.9). Built and run by
// test-unverified-prompt.sh.
#include "unverified_prompt.h"

#include <cstdio>
#include <string>

namespace {
int failures = 0;
void check(bool ok, const char* what) {
    if (!ok) {
        std::printf("FAIL  %s\n", what);
        ++failures;
    }
}
bool has(const std::string& text, const char* part) { return text.find(part) != std::string::npos; }
}  // namespace

int main() {
    const std::string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const std::string text = kiln::unverified_prompt_text(sha);
    // the owner's question, intact and first (0.2.0-dev.32.6), naming the build by its first 8 hex digits
    const std::string owner = "This game version is not verified by Kiln yet (build 01234567). Saves may not be safe and things may "
                              "not work right. Continue with mods anyway?";
    check(text.rfind(owner, 0) == 0, "the text starts with the owner's question, word for word");
    check(!has(text, "89abcdef0123"), "only the first 8 hex digits of the build");
    // what a No (a start without mods) does to a modded world, in the words the launcher uses too
    check(has(text, "\n\nStarting without mods: blocks and items that mods added to a modded world are deleted when the game "
                    "saves."),
          "the loss sentence follows the question as its own paragraph");
    // (0.2.0-dev.33.23) a No makes Kiln copy the worlds with mod content in them before the game reads one; with Kiln's
    // copies off (kiln.json new_build_backup.enabled false) only a launcher start backs the saves up
    check(has(text, "saves. Kiln copies such a world first, if the disk has room, to kiln\\backups\\new-build in the game folder."),
          "where a copy comes from");
    check(!has(text, "Only a start from Kiln's launcher"), "not the sentence from before the core made that copy");
    const std::string off = kiln::unverified_prompt_text(sha, {}, false);
    check(has(off, "Only a start from Kiln's launcher backs up your saves first.") && !has(off, "Kiln copies"), "copies off: no promise of one");
    check(text.find('\r') == std::string::npos, "MessageBoxW breaks lines at \\n");
    // (0.2.0-dev.32.14) the first start of the build: the core's backup was made just before the question, and the text
    // names it instead (save_backup.h); the question and the loss sentence stay as they are
    const std::string made = kiln::unverified_prompt_text(sha, "kiln\\backups\\new-build\\20261204T120000Z-0123456789ab");
    check(made.rfind(owner, 0) == 0, "with a backup: the owner's question first, word for word");
    check(has(made, "deleted when the game saves. Kiln backed up your saves before this question, in the game folder: "
                    "kiln\\backups\\new-build\\20261204T120000Z-0123456789ab."),
          "with a backup: where it is, after the loss sentence");
    check(!has(made, "Only a start from Kiln's launcher") && !has(made, "Kiln copies"), "with a backup: not the sentence for a start without one");
    // Enter gives Yes: the question opens with Yes focused (owner 2026-12-01, 0.2.0-dev.32.9)
    check(kiln::kUnverifiedPromptDefaultYes, "Yes is the default answer");
    // a short or empty hash never throws
    check(has(kiln::unverified_prompt_text("abc"), "(build abc)."), "a short hash as it is");
    check(has(kiln::unverified_prompt_text(""), "(build )."), "an empty hash");
    std::printf("unverified prompt: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
