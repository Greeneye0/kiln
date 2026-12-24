// SPDX-License-Identifier: MIT
// kiln.registry.declared in kiln-content.dll (declared.h, declared_table.h; DESIGN 6.2, lane G13): Kiln's own declared
// registries (schema/registry/kiln/*.json, compiled in as declared_kiln.g.h), the enabled mods' registries/<name>.json read
// once when kiln.content starts (before Kiln.Host loads a mod, so a pre-stage submit and every data pack can name them), the
// table registered, owner revokes routed to the Host. The stage (stage.cpp) merges the Host's specs and entries and hands it
// the result.
#include <windows.h>

#include <algorithm>
#include <filesystem>
#include <fstream>

#include "../content.h"
#include "../menulayout.h"
#include "../refs.h"
#include "declared.h"
#include "declared_kiln.g.h"
#include "declared_table.h"
#include "library_numbers.h"
#include "kiln_boot_collector.hpp"
#include "schema_ir.h"
#include "services/kiln_hooks.h"

namespace kc::registry::declared {

namespace {

namespace fs = std::filesystem;

const Schema& builtin() {
    static const Schema s = generated_schema();
    return s;
}

bool guarded_call(KilnRegistryDeclaredFn fn, KilnStr registry, KilnStr text, uint64_t generation, void* user) {
    __try {
        fn(registry, text, generation, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::optional<std::string> read_file(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    if (!f) return std::nullopt;
    std::string s((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    return s;
}

// Every enabled mod folder's registries/<name>.json (files by name; at most 64 per mod): one declaration each, its name
// "<mod>:<file stem>".
void read_mod_files() {
    size_t taken = 0, refused = 0;
    for (const fs::path& dir : mod_folder_list()) {
        const std::string mod = kiln::boot::mod_id_of(dir);
        std::error_code ec;
        if (mod.empty() || !fs::is_directory(dir / L"registries", ec)) continue;
        std::vector<fs::path> files;
        for (auto it = fs::directory_iterator(dir / L"registries", ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
            std::error_code fe;
            if (it->is_regular_file(fe) && it->path().extension() == L".json") files.push_back(it->path());
        }
        std::sort(files.begin(), files.end());
        if (files.size() > 64) {
            LOGW("registry: mod %s declares %zu registries; the first 64 by name are read", mod.c_str(), files.size());
            files.resize(64);
        }
        for (const fs::path& f : files) {
            const std::u8string stem8 = f.stem().u8string();
            const std::string stem(stem8.begin(), stem8.end()), source = "registries/" + stem + ".json";
            std::vector<std::string> errors;
            // review-gate-g13 R1: bounded before it is read; its "registry" compared without throwing (nlohmann's value() threw on
            // one that is no text, out of kiln-content's start)
            std::error_code se;
            const auto size = fs::file_size(f, se);
            const auto text = se || size > kMaxSchemaBytes ? std::nullopt : read_file(f);
            bool ok = false;
            if (!se && size > kMaxSchemaBytes) errors.push_back(source + ": a declaration is at most 1 MiB");
            else if (!text) errors.push_back(source + ": cannot be read");
            else {
                const json doc = json::parse(*text, nullptr, false, true);
                const std::string named = doc.is_object() && doc.contains("registry") && doc["registry"].is_string() ? doc["registry"].get<std::string>() : std::string();
                if (doc.is_object() && named != mod + ":" + stem)
                    errors.push_back(source + ": \"registry\" is \"" + named + "\", the file's name says \"" + mod + ":" + stem + "\"");
                else ok = host().declare_text(*text, mod, source, 0, false, builtin(), &errors);
            }
            if (ok) {
                ++taken;
                LOGI("registry: mod %s declares registry %s:%s (%s)", mod.c_str(), mod.c_str(), stem.c_str(), source.c_str());
            } else {
                ++refused;
                for (const std::string& e : errors) LOGW("registry: mod %s: declared registry refused: %s", mod.c_str(), e.c_str());
            }
        }
    }
    if (taken || refused) LOGI("registry: %zu declared registr%s from mods' registries/ folders, %zu refused", taken, taken == 1 ? "y" : "ies", refused);
}

void declare_kiln_own() {
    size_t n = 0;
    for (const auto& [name, text] : kKilnDeclared) {
        std::vector<std::string> errors;
        if (host().declare_text(text, "kiln", std::string("kiln:schema/registry/kiln/") + name + ".json", 0, true, builtin(), &errors)) ++n;
        else
            for (const std::string& e : errors) LOGE("registry: Kiln's own declared registry kiln:%s is refused: %s", name, e.c_str());
    }
    LOGI("registry: %zu of Kiln's own declared registries (kiln:*)", n);
}

}  // namespace

void bind_service(std::string (*bound_mod)(KilnOwner, bool*), std::string (*owner_text)(KilnOwner)) {
    if (!g_api) return;
    host().set_warn([](const std::string& w) { LOGW("registry: warning: %s", w.c_str()); });
    declare_kiln_own();
    read_mod_files();
    ml::bind_registry();  // kiln:stationMenus over kiln.stationmenus' layouts
    TableEnv env;
    env.bound_mod = bound_mod;
    env.owner_text = owner_text;
    env.known = [] { return &builtin(); };
    env.call = &guarded_call;
    const KilnResult rc = g_api->register_service(g_owner, KilnStr{KILN_REGISTRY_DECLARED_SERVICE, sizeof(KILN_REGISTRY_DECLARED_SERVICE) - 1},
                                                  table(env, &host()));
    if (rc != KILN_OK) LOGW("registry: kiln.registry.declared was not registered (rc %d)", rc);
    else {
        // Only the service view can publish this process-lifetime reader.
        // The managed host still has to attach an exact staged declaration.
        constexpr char key[] = "kiln.internal.registry.numbers";
        static const NumberReader reader = library_numbers(host());
        // kiln-game-value: not a game value: Kiln's private service ABI shared with NativeLibraryNumbers.Table.
        static_assert(sizeof(reader) == 56 && offsetof(NumberReader, row_size) == sizeof(KilnServiceHeader));
        const auto registered = g_api->register_service(g_owner, KilnStr{key, sizeof(key) - 1}, &reader);
        if (registered != KILN_OK) LOGW("registry: applied library numbers unavailable (rc %d)", registered);
    }
    // a revoked owner's live changes, subscriptions and (before the stage) code declarations go with it
    const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 1));
    if (hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(hooks->subscribe_owner_retiring) &&
        hooks->subscribe_owner_retiring) {
        KilnHandle handle = 0;
        hooks->subscribe_owner_retiring(g_owner, [](KilnOwner owner, void*) { host().owner_gone(owner); }, nullptr, &handle);
    }
}

}  // namespace kc::registry::declared
