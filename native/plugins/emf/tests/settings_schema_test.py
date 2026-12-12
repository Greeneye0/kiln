# SPDX-License-Identifier: MIT
# The schema file kiln-emf writes for the Kiln menu (settings.cpp settings_write_schema, contracts.md 5.5): the entry of a
# keybind setting carries "shared": true when mod.json says so (a key that acts on its own object never counts as a clash on
# the Keys page), and no other entry does, whatever its type or value. Production parse_def and settings_write_schema, no game.
from pathlib import Path
import subprocess
import sys
src, third, out = map(Path, sys.argv[1:])
s = (src / "settings.cpp").read_text()
def part(start, end):
    return s[s.index(start):s.index(end, s.index(start))]
code = r'''
#include <algorithm>
#include <atomic>
#include "settings_service.h"
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <filesystem>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>
#include "nlohmann/json.hpp"
using json = nlohmann::json;
constexpr const char* kPluginId = "kiln-emf";
constexpr const char* kPluginVersion = "0.1.0";
struct Mod { std::string id, name, version, side; bool enabled_default = true; };
struct { std::filesystem::path config = "config"; } P;
std::string lower(std::string_view v) { std::string r(v); for (char& c : r) c = std::tolower(static_cast<unsigned char>(c)); return r; }
bool iequals(std::string_view a, std::string_view b) { return lower(a) == lower(b); }
std::wstring to_wide(std::string_view v) { return {v.begin(), v.end()}; }
std::string path_utf8(const std::filesystem::path& p) { return p.generic_string(); }
void logf(int, const char*, ...) {}
std::string format(const char* fmt, ...) {
    char b[512]; va_list a; va_start(a, fmt); std::vsnprintf(b, sizeof b, fmt, a); va_end(a); return b;
}
std::map<std::filesystem::path, std::string> files;
bool read_file(const std::filesystem::path& p, std::string* out) { auto it = files.find(p); if (it == files.end()) return false; *out = it->second; return true; }
bool write_file_atomic(const std::filesystem::path& p, std::string_view d) { files[p] = std::string(d); return true; }
#define gmtime_s(t, s) gmtime_r(s, t)
std::string_view trim(std::string_view s) {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r')) s.remove_prefix(1);
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r')) s.remove_suffix(1);
    return s;
}
using Section = std::vector<std::pair<std::string, std::string>>;
''' + part("struct SettingDef {", "std::mutex g_mutex;") + r'''
std::mutex g_mutex; std::map<std::string, Store> g_stores;
''' + part("std::string num_text(", "SettingDef def_from_c(") + part("Store* store_of(", "const SettingDef* def_of(") + part("void settings_write_schema(", "std::string settings_summary(") + r'''
int failures = 0;
void check(bool ok, const char* what) { if (!ok) { ++failures; std::fprintf(stderr, "FAIL: %s\n", what); } }

// the entries the schema has for these mod.json settings, by key
std::map<std::string, json> schema_of(const char* settings) {
    files.clear(); g_stores.clear();
    Mod m{"demo", "Demo", "1.0", "", true};
    Store& st = g_stores["demo"]; st.mod = "demo";
    for (const auto& e : json::parse(settings)) {
        SettingDef d; std::string why;
        if (!parse_def(e, &d, &why)) { std::fprintf(stderr, "parse_def: %s\n", why.c_str()); ++failures; continue; }
        st.defs.push_back(d);
    }
    settings_write_schema(&m);
    const auto file = P.config / L".schema" / L"emf" / L"demo.json";
    std::map<std::string, json> by;
    if (!files.count(file)) { std::fprintf(stderr, "no schema file; have:"); for (auto& [k, v] : files) std::fprintf(stderr, " %s", k.string().c_str()); std::fputc(10, stderr); std::exit(1); }
    const json doc = json::parse(files.at(file));
    for (const auto& e : doc["entries"]) by[e["path"].get<std::string>()] = e;
    return by;
}

int main() {
    auto s = schema_of(R"([
        {"key": "toggle", "type": "keybind", "default": "F3", "label": "Toggle", "shared": true},
        {"key": "other", "type": "key", "default": "G", "shared": true},
        {"key": "plain", "type": "keybind", "default": "H"},
        {"key": "off", "type": "keybind", "default": "J", "shared": false},
        {"key": "odd", "type": "keybind", "default": "K", "shared": "yes"},
        {"key": "notakey", "type": "text", "default": "x", "shared": true},
        {"key": "flag", "type": "bool", "shared": true}
    ])");
    check(s.at("demo.toggle").value("shared", false) == true && s.at("demo.toggle")["emfType"] == "keybind", "a shared keybind says so");
    check(s.at("demo.other").value("shared", false) == true && s.at("demo.other")["emfType"] == "keybind", "type \"key\" is a keybind and says so too");
    check(s.at("demo.toggle")["default"] == "F3" && s.at("demo.toggle")["label"] == "Toggle", "the rest of the entry is as before");
    check(!s.at("demo.plain").contains("shared"), "a keybind without the field has none");
    check(!s.at("demo.off").contains("shared"), "shared: false writes nothing");
    check(!s.at("demo.odd").contains("shared"), "shared of the wrong shape counts as not shared");
    check(!s.at("demo.notakey").contains("shared"), "a text setting is never shared");
    check(!s.at("demo.flag").contains("shared"), "a bool setting is never shared");
    check(!s.at("demo.enabled").contains("shared"), "the mod's switch is not");
    if (failures) return 1;
    std::printf("EMF settings schema: shared keybinds ok\n");
}
'''
f = out / "settings_schema_test.cpp"
f.write_text(code)
subprocess.run(["g++", "-std=c++20", "-Wall", "-Wextra", "-Wno-unused-function", "-I" + str(src), "-I" + str(src / ".." / ".." / ".." / "core" / "abi"), "-I" + str(third), str(f), "-o", str(out / "settings_schema_test")], check=True)
subprocess.run([str(out / "settings_schema_test")], check=True)
