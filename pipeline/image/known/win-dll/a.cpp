// SPDX-License-Identifier: MIT
#include <windows.h>

#include <algorithm>
#include <format>
#include <map>
#include <string>
#include <vector>

std::string words(const std::vector<int>& v);

// __FILE__ is in it on purpose: a step sees its sources at the same path on every machine
extern "C" __declspec(dllexport) int known(char* out, int size) {
    std::map<std::string, std::vector<int>> m{{"a", {3, 1, 2}}, {"b", {9, 8}}};
    std::string all = std::format("{}:{} {}", __FILE__, __LINE__, GetCurrentProcessId() ? "" : "?");
    for (auto& [k, v] : m) {
        std::ranges::sort(v);
        all += std::format("{}={} ", k, words(v));
    }
    lstrcpynA(out, all.c_str(), size);
    return static_cast<int>(all.size());
}

BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID) { return TRUE; }
