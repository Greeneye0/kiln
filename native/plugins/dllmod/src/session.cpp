// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-dllmod: starts the packages through their own exports; what their code does is best effort, D13)
// kiln-dllmod: starting Enshrouded ModLoader packages at a world's start (src/session.h).
#include "session.h"

#include <algorithm>
#include <array>
#include <cstdio>
#include <map>
#include <set>
#include <utility>

#include "../../compat/compat.h"

namespace kdllmod {
namespace {

namespace fs = std::filesystem;
using kcompat::path_utf8;

// ---- each mod's log function and context ----
// write_log takes nothing but the text, so each started mod gets a function of its own that knows whose line it is
// (kiln.log "[dllmod:<id>] ..."). 64 of them; a 65th mod and later share the last one ("[dllmod:mods] ...").
constexpr size_t kThunks = 64;
std::string g_tags[kThunks + 1];
LogSink g_sink;
ModContext g_contexts[kThunks + 1];
char g_world[33] = {};

// Copies at most 4096 bytes of a mod's C string; false when reading it faults (a bad pointer from the mod).
bool copy_text(const char* text, char* out, size_t cap, size_t* len) {
    __try {
        size_t n = 0;
        while (n + 1 < cap && text[n]) {
            out[n] = text[n];
            ++n;
        }
        out[n] = 0;
        *len = n;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void emit(size_t slot, const char* text) {
    if (!text || !g_sink) return;
    char buf[4097];
    size_t n = 0;
    if (!copy_text(text, buf, sizeof buf, &n)) return;
    std::string line(buf, n);
    while (!line.empty() && (line.back() == '\n' || line.back() == '\r')) line.pop_back();
    g_sink(KILN_LOG_INFO, g_tags[slot], line);
}

template <size_t N>
void __cdecl thunk(const char* text) {
    emit(N, text);
}

template <size_t... I>
constexpr std::array<void(__cdecl*)(const char*), sizeof...(I)> make_thunks(std::index_sequence<I...>) {
    return {&thunk<I>...};
}
const auto kThunkTable = make_thunks(std::make_index_sequence<kThunks + 1>{});

// One per plan item. The menu's check is for reporting only. Check the current files at world start
// and keep their paths open through the loader call, including while other packages initialize.
struct PlanDll {
    kcompat::CheckedDll checked;
    fs::path path;    // where the package says it is: the loader takes a library's name and what it needs from here
    fs::path target;  // behind a link: the file that is held (empty: `path` itself)
};

// ---- guarded calls into a mod ----
HMODULE load(const PlanDll& dll, DWORD* error, DWORD* fault) {
    *error = 0;
    *fault = 0;
    __try {
        // the package's own folder and System32: the DLLs it depends on come from there, never from the game folder
        HMODULE h = LoadLibraryExW(dll.path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!h) *error = GetLastError();
        return h;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *fault = GetExceptionCode();
        return nullptr;
    }
}

int call_configure(ConfigureFn fn, const char* world, const char* text, DWORD* fault) {
    __try {
        return fn(world, text);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *fault = GetExceptionCode();
        return -1;
    }
}

int call_initialize(InitializeFn fn, const ModContext* ctx, DWORD* fault) {
    __try {
        return fn(ctx);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *fault = GetExceptionCode();
        return -1;
    }
}

std::string hex32(DWORD v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08lX", static_cast<unsigned long>(v));
    return b;
}

std::string lower(std::string s) { return kcompat::lower(s); }

}  // namespace

bool has_package_header(const fs::path& dll) {
    fs::path manifest = dll;
    manifest += L".mod";
    std::ifstream f(manifest, std::ios::binary);
    if (!f) return false;
    char head[64] = {};
    f.read(head, sizeof head - 1);
    std::string_view s(head, static_cast<size_t>(f.gcount()));
    if (s.substr(0, 3) == "\xEF\xBB\xBF") s.remove_prefix(3);
    return s.substr(0, kPackageHeader.size()) == kPackageHeader &&
           (s.size() == kPackageHeader.size() || s[kPackageHeader.size()] == '\r' || s[kPackageHeader.size()] == '\n');
}

bool read_manifest(const fs::path& dll, Manifest* out, std::string* error) {
    fs::path manifest = dll;
    manifest += L".mod";
    std::error_code ec;
    const auto size = fs::file_size(manifest, ec);
    if (ec) {
        *error = "no " + path_utf8(manifest.filename()) + " beside it";
        return false;
    }
    if (size > kManifestMax) {
        *error = path_utf8(manifest.filename()) + " is larger than 16 KiB";
        return false;
    }
    std::string text;
    if (!kcompat::read_file(manifest, &text)) {
        *error = "cannot read " + path_utf8(manifest);
        return false;
    }
    if (!parse_manifest(text, out, error)) {
        *error = path_utf8(manifest.filename()) + ": " + *error;
        return false;
    }
    return true;
}

std::vector<fs::path> package_dlls(const fs::path& folder) {
    std::vector<fs::path> out;
    std::error_code ec;
    for (const auto& e : fs::directory_iterator(folder, ec)) {
        if (!e.is_regular_file(ec) || lower(path_utf8(e.path().extension())) != ".dll") continue;
        fs::path m = e.path();
        m += L".mod";
        if (fs::is_regular_file(m, ec)) out.push_back(e.path());
    }
    std::sort(out.begin(), out.end());
    return out;
}

bool Session::resident() const {
    std::lock_guard lock(mu_);
    return resident_;
}

std::string Session::world() const {
    std::lock_guard lock(mu_);
    return world_;
}

size_t Session::started() const {
    std::lock_guard lock(mu_);
    return static_cast<size_t>(std::count_if(mods.begin(), mods.end(), [](const Mod& m) { return m.status == "started"; }));
}

size_t Session::failed() const {
    std::lock_guard lock(mu_);
    return static_cast<size_t>(
        std::count_if(mods.begin(), mods.end(), [](const Mod& m) { return m.status == "failed" || m.status == "rejected"; }));
}

bool Session::may_join(std::string* why) const {
    std::lock_guard lock(mu_);
    if (!resident_) return true;
    *why = "Mods for Enshrouded ModLoader are loaded in this game session (started for a world of your own), and they "
           "are made for your own worlds only. Restart Enshrouded to join another player's world.";
    return false;
}

bool Session::start_world(const std::string& world_id, std::string* why) {
    std::lock_guard lock(mu_);
    auto say = [&](int level, const std::string& mod, const std::string& text) {
        if (log) log(level, mod, text);
    };
    if (tainted_) {
        *why = "A mod for Enshrouded ModLoader failed to start earlier in this game session and may be loaded half started. "
               "Restart Enshrouded before you start a world (kiln/logs/kiln.log names the mod).";
        return false;
    }
    std::vector<Mod*> wanted;
    for (auto& m : mods) {
        if (!m.enabled || !m.manifest.is_mod) continue;
        if (m.status == "rejected") {
            // fail closed: a world started without a mod it has items of can lose them when it saves
            *why = (m.name.empty() ? m.id : m.name) + " (a mod for Enshrouded ModLoader) cannot run: " + m.reason +
                   ". Switch it off in the Kiln launcher (or fix it), then start the world again.";
            return false;
        }
        // a skipped one is still wanted: the check below refuses the world until it may start again
        if (m.status == "waiting" || m.status == "started" || m.crash_skipped) wanted.push_back(&m);
    }
    if (committed_) {
        if (world_.empty() || world_ == world_id) return true;
        *why = "The mods for Enshrouded ModLoader were started for another world in this game session. They start once per "
               "game session, for one world: restart Enshrouded to play this world with them.";
        return false;
    }
    if (wanted.empty()) return true;
    if (!valid_world_id(world_id)) {
        *why = "Kiln could not read this world's id, which the mods for Enshrouded ModLoader need, so it started none of "
               "them. Restart Enshrouded and try again; kiln/logs/kiln.log has the details.";
        return false;
    }

    // the load order: required packages first, each once
    std::map<std::string, Mod*> by_package;
    std::vector<fs::path> roots;
    for (auto& m : mods) by_package[m.package] = &m;
    for (Mod* m : wanted)
        if (std::find(roots.begin(), roots.end(), m->root) == roots.end()) roots.push_back(m->root);
    std::map<std::string, PlanDll> files;
    auto lookup = [&](const std::string& id, PlanItem* item) {
        item->id = id;
        if (auto it = by_package.find(id); it != by_package.end()) {
            item->manifest = it->second->manifest;
            auto& dll = files[id];
            dll.path = it->second->dll;
            if (!dll.checked.open(dll.path.parent_path(), dll.path, kInitializeExport))
                item->error = dll.checked.error.find(kInitializeExport) != std::string::npos
                                  ? "does not export EnshroudedModInitialize"
                                  : dll.checked.error;
            return true;
        }
        for (const auto& root : roots) {
            const fs::path dll = root / kcompat::to_wide(id);
            std::error_code ec;
            if (!fs::is_regular_file(dll, ec)) continue;
            auto& file = files[id];
            file.path = dll;
            const fs::path target = fs::canonical(dll, ec);
            const fs::path expected = ec ? fs::path() : (fs::canonical(root, ec) / kcompat::to_wide(id)).make_preferred();
            if (!ec && _wcsicmp(expected.c_str(), target.c_str()) != 0) {
                file.target = target;
                if (warned_links_.insert(target).second)
                    say(KILN_LOG_WARN, id, "linked library " + id + " loads from " + path_utf8(target));
            }
            // Libraries have no required export, and one that loaded so far keeps loading: a link is followed, and one
            // that cannot be held (a network drive, a folder above it that may not be read) is said and loaded as it is.
            const fs::path& held = file.target.empty() ? file.path : file.target;
            if (!file.checked.CheckedPath::open(held.parent_path(), held, true)) {
                // One the loader could not open either: say so now, while nothing is loaded and the start can be repeated.
                HANDLE h = CreateFileW(held.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
                if (h == INVALID_HANDLE_VALUE) {
                    item->error = file.checked.error;
                    return true;
                }
                CloseHandle(h);
                if (warned_links_.insert(file.path).second)
                    say(KILN_LOG_WARN, id, "library " + id + " is not kept unchanged until it loads: " + file.checked.error);
            }
            read_manifest(dll, &item->manifest, &item->error);
            return true;
        }
        item->error = "the package is not there (Kiln looked in " + (roots.empty() ? std::string("no folder") : path_utf8(roots[0])) + ")";
        return true;
    };
    std::vector<std::string> wanted_ids;
    for (Mod* m : wanted) wanted_ids.push_back(m->package);
    std::vector<PlanItem> plan;
    std::string error;
    if (!make_plan(wanted_ids, lookup, &plan, &error)) {
        *why = "The mods for Enshrouded ModLoader cannot start: " + error + ".";
        say(KILN_LOG_ERROR, "", "world start refused: " + error);
        return false;
    }

    // the crash guard, before anything is loaded: a package it skips keeps the world closed, as a rejected one does (a
    // world started without a mod it has items of can lose them when it saves). Asking also takes one off the list when
    // its file changed.
    for (const auto& item : plan) {
        if (!mark_start) break;
        Mod* m = by_package.count(item.id) ? by_package[item.id] : nullptr;
        const std::string shown = m && !m->name.empty() ? m->name : item.id;
        std::string skipped;
        mark_start(m ? m->id : item.id, shown, files.at(item.id).path, &skipped);  // the returned mark ends at once
        if (!skipped.empty()) {
            if (m) {
                m->status = "skipped";
                m->reason = skipped;
                m->crash_skipped = true;
            }
            *why = shown + " (a mod for Enshrouded ModLoader) was " + skipped +
                   ". Press Try again in the Kiln launcher or on the Mods page, or switch it off, then start the world again.";
            say(KILN_LOG_WARN, m ? m->id : item.id, "world start refused: " + skipped);
            return false;
        }
        if (m && m->crash_skipped) {  // Try again, or a changed file
            m->status = "waiting";
            m->reason.clear();
            m->crash_skipped = false;
        }
    }

    // before anything runs: each DLL once, none already in the process, the exports the package format asks for, and
    // each mod's settings
    std::set<std::string> names;
    for (const auto& item : plan) {
        const fs::path& dll = files.at(item.id).path;
        const std::string base = lower(path_utf8(dll.filename()));
        if (!names.insert(base).second) {
            *why = "Two packages have a DLL named " + base + ": Windows would load only one of them.";
            return false;
        }
        if (GetModuleHandleW(dll.filename().c_str())) {
            *why = item.id + " is already loaded by something else in the game (another loader, or a copy of it added as a "
                   "plain DLL mod), so Kiln does not start it a second time.";
            return false;
        }
        if (item.manifest.is_mod && !item.manifest.settings.empty() && !kcompat::pe_exports_name(dll, kConfigureExport)) {
            *why = item.id + " has settings but does not export EnshroudedModConfigure.";
            return false;
        }
        if (!item.manifest.is_mod && kcompat::pe_exports_name(dll, kInitializeExport)) {
            *why = item.id + " says it is a library but exports EnshroudedModInitialize.";
            return false;
        }
    }
    for (Mod* m : wanted) {
        m->settings.clear();
        m->settings_from.clear();
        if (m->manifest.settings.empty()) continue;
        Values v;
        std::string from, err;
        if (!settings || !settings(*m, world_id, &v, &from, &err)) {
            m->status = "rejected";
            m->reason = err;
            *why = (m->name.empty() ? m->id : m->name) + ": " + err + ".";
            return false;
        }
        m->settings = std::move(v);
        m->settings_from = std::move(from);
    }

    // run them
    std::memcpy(g_world, world_id.data(), 32);
    g_world[32] = 0;
    g_sink = log;
    world_ = world_id;
    tainted_ = true;
    size_t slot = 0;
    for (const auto& item : plan) {
        Mod* m = by_package.count(item.id) ? by_package[item.id] : nullptr;
        const std::string tag = m ? m->id : item.id;
        const fs::path dll = files.at(item.id).path;
        std::string skipped;  // asked above; this writes the start down until this package's start returns
        const std::shared_ptr<void> mark =
            mark_start ? mark_start(tag, m && !m->name.empty() ? m->name : item.id, dll, &skipped) : nullptr;
        DWORD err = 0, fault = 0;
        std::error_code moved;
        const fs::path& target = files.at(item.id).target;
        // the held file is the link's target as it was checked; the link itself is the player's and may be set anew
        const bool same = target.empty() || (_wcsicmp(fs::canonical(dll, moved).c_str(), target.c_str()) == 0 && !moved);
        HMODULE h = same ? load(files.at(item.id), &err, &fault) : nullptr;
        files.erase(item.id);  // Windows now owns the image, or the load failed
        resident_ = resident_ || h || fault;
        auto fail = [&](const std::string& reason) {
            if (m) {
                m->status = "failed";
                m->reason = reason;
            }
            say(KILN_LOG_ERROR, tag, reason);
            *why = (m && !m->name.empty() ? m->name : item.id) + " (a mod for Enshrouded ModLoader) failed to start: " + reason +
                   ". Restart Enshrouded; switch the mod off in the Kiln launcher if it keeps failing.";
            return false;
        };
        if (!same) return fail("the link " + path_utf8(dll) + " points to another file since it was checked");
        if (!h)
            return fail(fault ? "loading " + path_utf8(dll) + " faulted (" + hex32(fault) + ")"
                              : "Windows could not load " + path_utf8(dll) + " (error " + std::to_string(err) + ")");
        HMODULE pinned = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, reinterpret_cast<LPCWSTR>(h), &pinned);
        if (!item.manifest.is_mod) {
            say(KILN_LOG_INFO, tag, "library " + item.id + " " + item.manifest.version + " loaded");
            continue;
        }
        const size_t s = slot < kThunks ? slot++ : kThunks;
        g_tags[s] = s < kThunks ? tag : std::string("mods");
        g_contexts[s] = ModContext{sizeof(ModContext), 1, g_world, kThunkTable[s]};
        if (!item.manifest.settings.empty()) {
            auto configure = reinterpret_cast<ConfigureFn>(reinterpret_cast<void*>(GetProcAddress(h, kConfigureExport)));
            const std::string text = settings_text(m ? m->settings : defaults(item.manifest));
            fault = 0;
            const int r = configure ? call_configure(configure, g_world, text.c_str(), &fault) : 0;
            if (r != 1)
                return fail(fault ? "EnshroudedModConfigure faulted (" + hex32(fault) + ")"
                                  : "EnshroudedModConfigure refused its settings (returned " + std::to_string(r) + ")");
        }
        auto initialize = reinterpret_cast<InitializeFn>(reinterpret_cast<void*>(GetProcAddress(h, kInitializeExport)));
        fault = 0;
        const int r = initialize ? call_initialize(initialize, &g_contexts[s], &fault) : 0;
        if (r != 1)
            return fail(fault ? "EnshroudedModInitialize faulted (" + hex32(fault) + ")"
                              : "EnshroudedModInitialize returned " + std::to_string(r) + " (not 1: the mod did not start)");
        if (m) {
            m->status = "started";
            m->reason.clear();
        }
        say(KILN_LOG_INFO, tag,
            "started " + item.id + " " + item.manifest.version + " for world " + world_id +
                (m && !m->settings.empty() ? " (settings: " + m->settings_from + ")" : ""));
    }
    committed_ = true;
    tainted_ = false;
    return true;
}

}  // namespace kdllmod
