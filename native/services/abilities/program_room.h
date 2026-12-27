// SPDX-License-Identifier: MIT
// kiln.abilities: the room of a world's effect program list (the ImpactRegistry's id map; docs/re/abilities.md "Program
// room"), since 0.2.0-dev.33.40. The pure parts: which mod a program is from, and the line that says the list is full.
// No game data here; tests/programs_test.cpp runs it.
#pragma once
#include <algorithm>
#include <cstdint>
#include <map>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

namespace kab {

// Which mod serves which program: GUID text -> mod id, from kiln.assets' registry_json (ids "<mod>:impactProgram/<guid>",
// and "<mod>:impactProgram/code/<guid>" for one registered from code). A text scan: the document can have 10,000 entries.
inline std::unordered_map<std::string, std::string> program_mods(std::string_view json) {
    std::unordered_map<std::string, std::string> out;
    constexpr std::string_view kKind = ":impactProgram/", kCode = "code/";
    for (size_t at = json.find(kKind); at != std::string_view::npos; at = json.find(kKind, at + 1)) {
        const size_t quote = json.rfind('"', at);
        size_t g = at + kKind.size();
        if (json.substr(g, kCode.size()) == kCode) g += kCode.size();
        if (quote == std::string_view::npos || at - quote - 1 == 0 || at - quote > 200 || g + 36 >= json.size() || json[g + 36] != '"') continue;
        const std::string_view mod = json.substr(quote + 1, at - quote - 1);
        if (mod != "game") out.emplace(json.substr(g, 36), mod);
    }
    return out;
}

// "alpha 1628, beta 90, 2 more mods 12": the most first, at most `top` names.
inline std::string most_first(const std::map<std::string, uint32_t>& by, size_t top = 5) {
    std::vector<std::pair<std::string, uint32_t>> v(by.begin(), by.end());
    std::stable_sort(v.begin(), v.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    std::string s;
    uint32_t rest = 0;
    for (size_t i = 0; i < v.size(); ++i)
        if (i < top) s += (s.empty() ? "" : ", ") + v[i].first + " " + std::to_string(v[i].second);
        else rest += v[i].second;
    if (rest) s += ", " + std::to_string(v.size() - top) + " more " + std::to_string(rest);
    return s;
}

// kiln.log's one line about a list that is full. Doctor reads it (crates/kiln-manage/src/doctor): its first words stay.
struct FullList {
    uint32_t used = 0;
    uint64_t places = 0;                    // 0: the list can't be read
    std::map<std::string, uint32_t> in;     // mod -> its programs in the list
    std::map<std::string, uint32_t> out;    // mod -> its programs with no place
    std::string why;                        // why Kiln can't make it longer ("" says nothing)
};
inline std::string full_line(const FullList& f) {
    uint32_t left = 0;
    for (const auto& [mod, n] : f.out) left += n;
    std::string s = !f.places ? "the game's list of effect programs can't be read"
                  : f.used < f.places ? "the game's list of effect programs can't be written"
                  : "the game's list of effect programs is full: " + std::to_string(f.used) + " of " + std::to_string(f.places) + " places used";
    s += ", " + std::to_string(left) + " program(s) of mods left out. Spells, buffs and other effects that need them do nothing in this world.";
    if (!f.in.empty()) s += " Most of the list is from: " + most_first(f.in) + ".";
    s += " Left out: " + most_first(f.out) + ".";
    if (!f.why.empty()) s += " Kiln can't make the list longer: " + f.why + ".";
    return s + " The next world tries them again.";
}

}  // namespace kab
