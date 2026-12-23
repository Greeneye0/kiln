// SPDX-License-Identifier: MIT
// What Kiln does around the game's texture loader (texture_pool_hook.cpp), against a made-up constructor: whose call is
// touched, that the caller's settings come back, what a refused pool leaves, and that nothing happens without mods. The hook goes
// through the real kiln_hook.hpp and a made-up kiln.hooks. No game. Every case is a start of its own: a process of its own.
#include <sys/wait.h>
#include <unistd.h>

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../core.h"
#include "../texture_pool_hook.h"
#include "kiln_hook.hpp"

namespace tp = kvx::texpool;

namespace {

constexpr uint64_t MiB = tp::kMiB;
int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    g_failed += !ok;
}

std::vector<std::pair<int, std::string>> g_said;
bool said(int level, const char* part) {
    for (const auto& [l, t] : g_said)
        if (l == level && t.find(part) != std::string::npos) return true;
    return false;
}

// ---- the game ----
struct Device {
    uint8_t pad[0x408] = {};
};
struct Config {  // as the effects' caller fills it on its stack
    Device* device;
    uint8_t before[0x18];
    uint64_t pool;
    uint32_t skip, slots;
    uint8_t after[8];
};
static_assert(offsetof(Config, pool) == 0x20 && offsetof(Config, skip) == 0x28 && offsetof(Config, slots) == 0x2c);

Device g_device;
uint64_t g_free = 0;             // the largest pool the device gives
std::vector<Config> g_calls;     // the settings of each call of the constructor
int g_loader = 0;
void* create(void* allocator, void* config) {
    check(allocator == &g_free, "the constructor gets the game's allocator");
    g_calls.push_back(*static_cast<Config*>(config));
    return g_calls.back().pool <= g_free ? &g_loader : nullptr;
}

// ---- kiln.hooks and Kiln's table ----
constexpr uintptr_t kEffects = 0x1234, kOther = 0x5678;
uintptr_t g_caller = 0;
void* g_handler = nullptr;
int g_installs = 0, g_reads = 0, g_writes = 0, g_subscribed = 0;
uintptr_t g_unreadable = 0;
bool g_refuse_hook = false, g_no_feature = false, g_no_memory = false, g_no_log = false;
KilnLogLineFn g_log = nullptr;

std::string str(KilnStr s) { return {s.ptr, s.len}; }
KilnResult KILN_CALL h_read(uintptr_t a, void* out, size_t n) {
    ++g_reads;
    if (a == g_unreadable) return KILN_ERR_NOT_FOUND;
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return KILN_OK;
}
KilnResult KILN_CALL h_write(uintptr_t, const void*, size_t) { return ++g_writes, KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL h_raw_detour(KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) {
    if (g_refuse_hook) return KILN_ERR_UNAVAILABLE;
    check(target == reinterpret_cast<uintptr_t>(&create), "the loader's constructor is hooked");
    ++g_installs, g_handler = fn, *original = reinterpret_cast<void*>(target), *out = 7;
    return KILN_OK;
}
uintptr_t KILN_CALL h_caller(KilnHandle h) { return h == 7 ? g_caller : 0; }
KilnHooksApi g_hooks_table{};
const void* KILN_CALL k_service(KilnStr name, uint32_t) { return str(name) == KILN_HOOKS_SERVICE ? &g_hooks_table : nullptr; }
bool KILN_CALL k_feature(KilnStr name) {
    return str(name) == "vfx.texture_pool" ? !g_no_feature : str(name) == "vfx.texture_memory" && !g_no_memory;
}
KilnResult KILN_CALL k_symbol(KilnStr name, uintptr_t* out) {
    if (str(name) == "vfx/TextureLoaderCreate") return *out = reinterpret_cast<uintptr_t>(&create), KILN_OK;
    if (str(name) == "vfx/TextureLoaderEffectsReturn") return *out = kEffects, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL k_constant(KilnStr name, int64_t* out) {
    static const std::map<std::string, int64_t> values = {{"vfx/texture_config.pool", 0x20}, {"vfx/texture_config.skip", 0x28},
        {"vfx/texture_config.slots", 0x2c}, {"vfx/device.properties", 0x280}, {"vfx/device_properties.memory", 0x180}};
    const auto it = values.find(str(name));
    return it == values.end() ? KILN_ERR_NOT_FOUND : (*out = it->second, KILN_OK);
}
KilnResult KILN_CALL k_subscribe_log(KilnOwner, KilnLogLineFn fn, void*, KilnHandle* out) {
    if (g_no_log) return KILN_ERR_UNAVAILABLE;
    return ++g_subscribed, g_log = fn, *out = 9, KILN_OK;
}
KilnApi g_api{};

void start(uint64_t memory = 8192 * MiB) {
    g_hooks_table.header = {sizeof(KilnHooksApi), KILN_HOOKS_VERSION};
    g_hooks_table.read = &h_read, g_hooks_table.write = &h_write, g_hooks_table.raw_detour = &h_raw_detour, g_hooks_table.caller = &h_caller;
    g_api.size = sizeof g_api;
    g_api.service = &k_service, g_api.feature = &k_feature, g_api.symbol = &k_symbol, g_api.constant = &k_constant;
    g_api.subscribe_log = &k_subscribe_log;
    std::memcpy(g_device.pad + 0x280 + 0x180, &memory, sizeof memory);
    g_free = memory;
    tp::start(&g_api, 1);
}

// The game makes a loader from `from`: through Kiln's handler where the constructor is hooked. The settings must be the caller's own after.
void* game_makes(uintptr_t from, uint64_t pool = 256 * MiB, uint32_t skip = 0) {
    Config config;
    std::memset(&config, 0xa5, sizeof config);
    config.device = &g_device, config.pool = pool, config.skip = skip, config.slots = 512;
    const Config was = config;
    g_caller = from;
    void* loader = g_handler ? reinterpret_cast<void* (*)(void*, void*)>(g_handler)(&g_free, &config) : create(&g_free, &config);
    check(!std::memcmp(&config, &was, sizeof config), "the caller's settings are its own again");
    return loader;
}
bool own_call(const Config& c, uint64_t pool = 256 * MiB) { return c.pool == pool && c.slots == 512 && c.device == &g_device; }

// 1024x1024 BC7 textures of 1.375 MiB each: `n` of them
std::vector<tp::Texture> textures(int n) {
    std::vector<tp::Texture> out;
    for (int i = 0; i < n; ++i) out.push_back({"More Spells", "t" + std::to_string(i), 1024, 1024, 11, 5, 16});
    return out;
}
void game_logs(const char* line) { g_log(KILN_LOG_ERROR, KilnStr{line, std::strlen(line)}, nullptr); }

// ---- the cases ----
void without_mods() {
    start();
    check(tp::hold_textures(), "no mod textures: preloads hold");
    tp::set_mods({});
    check(game_makes(kEffects) == &g_loader && g_calls.size() == 1 && own_call(g_calls[0]), "the game's own call, once");
    check(!g_installs && !g_subscribed && !g_reads && g_said.empty() && tp::hold_textures(), "nothing hooked, watched, read or said");
}
void with_mods() {
    start();
    tp::set_mods(textures(40));  // 55 MiB + 5 for the driver + 16
    check(g_installs == 1 && g_subscribed == 1, "hooked and watched once");
    check(game_makes(kOther, 128 * MiB) == &g_loader && g_calls.size() == 1 && own_call(g_calls[0], 128 * MiB), "the other loader is made as it was");
    check(game_makes(kEffects) == &g_loader && g_calls.size() == 2 && own_call(g_calls[1], (256 + 76) * MiB), "the effects' loader gets the larger pool, nothing else changes");
    check(said(KILN_LOG_INFO, "and 55 MiB of mods (More Spells 55) in a pool of 332 MiB"), "the boot line");
    check(tp::hold_textures() && !g_writes, "preloads hold; nothing goes through the raw tier");
}
void refused() {
    start();
    tp::set_mods(textures(40));
    g_free = 300 * MiB;
    check(game_makes(kEffects) == &g_loader && g_calls.size() == 2 && own_call(g_calls[0], 332 * MiB) && own_call(g_calls[1]),
          "refused: once more, exactly as the game asked");
    check(said(KILN_LOG_WARN, "could not make a pool of 332 MiB: it has its own 256 MiB") && !tp::hold_textures(), "said, and nothing is held");
}
void refused_twice() {
    start();
    tp::set_mods(textures(40));
    g_free = 100 * MiB;
    check(game_makes(kEffects) == nullptr && g_calls.size() == 2 && own_call(g_calls[1]), "the game's own pool refused too: null, as without Kiln, after one more try");
    check(said(KILN_LOG_ERROR, "nor its own of 256 MiB") && !tp::hold_textures() && !said(KILN_LOG_WARN, "without Kiln"), "said");
}
void no_room_on_the_card() {
    start();
    uint64_t memory = 256 * MiB;  // a sixteenth: 16 MiB
    std::memcpy(g_device.pad + 0x400, &memory, sizeof memory);
    tp::set_mods(textures(40));
    game_makes(kEffects);
    check(g_calls.size() == 1 && own_call(g_calls[0], 272 * MiB) && said(KILN_LOG_WARN, "may not fit") && !tp::hold_textures(), "the bound holds, and is said");
}
void memory_unknown() {
    g_no_memory = true;
    start(4096 * MiB);
    tp::set_mods(textures(400));
    game_makes(kEffects, 80 * MiB, 1);
    check(g_calls.size() == 1 && own_call(g_calls[0], 112 * MiB) && said(KILN_LOG_WARN, "graphics memory is not known"), "the small share");
}
void unreadable() {
    start();
    tp::set_mods(textures(40));
    Config config{};
    config.device = &g_device, config.pool = 256 * MiB, config.slots = 512;
    g_caller = kEffects, g_unreadable = reinterpret_cast<uintptr_t>(&config.pool);
    void* loader = reinterpret_cast<void* (*)(void*, void*)>(g_handler)(&g_free, &config);
    check(loader == &g_loader && g_calls.size() == 1 && own_call(g_calls[0]), "settings that do not read: the game's own call");
    check(said(KILN_LOG_WARN, "do not read as expected") && !tp::hold_textures(), "said, and nothing is held");
}
void strange_settings() {
    start();
    tp::set_mods(textures(40));
    game_makes(kEffects, 5);
    check(g_calls.size() == 1 && own_call(g_calls[0], 5) && said(KILN_LOG_WARN, "do not read as expected"), "a pool of 5 bytes is no pool: left alone");
}
void taken_back() {
    start();
    tp::set_mods(textures(40));
    tp::set_mods({});
    game_makes(kEffects);
    check(g_calls.size() == 1 && own_call(g_calls[0]) && g_said.empty() && tp::hold_textures(), "a build taken back: the game's own call, nothing said");
    game_logs("[graphics] Could not create texture 'one'");
    check(g_said.empty(), "nor a warning");
    tp::set_mods(textures(40));
    check(g_installs == 1 && g_subscribed == 1, "built again: still one hook");
    game_makes(kEffects);
    check(own_call(g_calls[1], 332 * MiB), "and the larger pool");
    game_logs("[graphics] Could not create texture 'one'");
    check(said(KILN_LOG_WARN, "no room in the game's pool for 'one'"), "and the warning, which the first line had not used up");
}
void hook_refused() {
    g_refuse_hook = true;
    start();
    tp::set_mods(textures(40));
    check(game_makes(kEffects) == &g_loader && own_call(g_calls[0]), "no hook: the game's own call");
    check(said(KILN_LOG_WARN, "can't enlarge the game's pool in this start") && !tp::hold_textures(), "said, and nothing is held");
}
void unknown_build() {
    g_no_feature = true;
    start();
    tp::set_mods(textures(40));
    check(!g_installs && said(KILN_LOG_WARN, "can't enlarge the game's pool in this start"), "a build without the signatures: not hooked, said");
    game_logs("[texture_loader] Failed to create texture id '0f3a', out of (free list) memory!");
    check(said(KILN_LOG_WARN, "all of the game's texture slots"), "a full table is still said");
}
void never_seen() {
    start();
    tp::set_mods(textures(40));
    check(!tp::hold_textures() && said(KILN_LOG_WARN, "made its pool without Kiln"), "a world runs and the loader never came by: said, nothing held");
    g_said.clear();
    check(!tp::hold_textures() && g_said.empty(), "once");
}
void a_texture_without_room() {
    start();
    tp::set_mods(textures(40));
    game_makes(kEffects);
    g_said.clear();
    game_logs("[graphics] another line");
    check(g_said.empty(), "another line of the game's");
    game_logs("[graphics] Could not create texture 'one'");
    game_logs("[graphics] Could not create texture 'two'");
    check(g_said.size() == 1 && said(KILN_LOG_WARN, "'one': effects that use it are invisible. Most used by More Spells 55 MiB"), "the first one is answered, once");
}
void no_log() {
    g_no_log = true;
    start();
    tp::set_mods(textures(40));
    game_makes(kEffects);
    check(own_call(g_calls[0], 332 * MiB) && said(KILN_LOG_WARN, "log is not readable"), "without the game's log the pool still grows");
}

}  // namespace

void kvx::vlog(int level, const char* fmt, ...) {
    char text[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    g_said.emplace_back(level, text);
}

int main() {
    const std::pair<const char*, void (*)()> cases[] = {{"without mods", without_mods}, {"with mods", with_mods}, {"refused", refused},
        {"refused twice", refused_twice}, {"no room on the card", no_room_on_the_card}, {"memory unknown", memory_unknown}, {"unreadable", unreadable},
        {"strange settings", strange_settings}, {"taken back", taken_back}, {"hook refused", hook_refused}, {"unknown build", unknown_build},
        {"never seen", never_seen}, {"a texture without room", a_texture_without_room}, {"no log", no_log}};
    int failed = 0;
    for (const auto& [name, run] : cases) {
        std::printf("-- %s\n", name);
        std::fflush(stdout);
        const pid_t child = fork();
        if (!child) {
            run();
            std::fflush(stdout);
            _exit(g_failed != 0);
        }
        int status = 1;
        if (child < 0 || waitpid(child, &status, 0) != child || status) ++failed, std::printf("FAIL %s: status %d\n", name, status);
    }
    std::printf("texture-pool-hook-test: %s\n", failed ? "FAILED" : "all passed");
    return failed ? 1 : 0;
}
