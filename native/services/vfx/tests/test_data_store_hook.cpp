// SPDX-License-Identifier: MIT
// What Kiln does around the game's effect data store (data_store_hook.cpp), against a made-up buffer create and allocator init: whose
// calls are touched, that the caller's descriptor comes back, that the allocator is never larger than the buffer, and that nothing
// happens without mods. The hooks go through the real kiln_hook.hpp and a made-up kiln.hooks. No game. Every case is a start of
// its own: a process of its own.
#include <sys/wait.h>
#include <unistd.h>

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <thread>
#include <vector>

#include "../core.h"
#include "../data_store_hook.h"
#include "kiln_hook.hpp"

namespace ds = kvx::datastore;

namespace {

constexpr uint32_t KiB = ds::kKiB;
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
int times(const char* part) {
    int n = 0;
    for (const auto& [l, t] : g_said) n += t.find(part) != std::string::npos;
    return n;
}

bool g_textures_fit = true;

// ---- the game ----
struct Desc {  // as the effects' system fills it on its stack
    uint64_t size;
    uint32_t usage;
    uint8_t after[12];
};
struct Made {
    void* device;
    Desc desc;
};
struct Init {
    void* self;
    void* host;
    uint32_t size, blocks;
};
int g_device = 0, g_host = 0, g_allocator = 0, g_buffer = 0;
uint64_t g_free = 0;  // the largest buffer the device gives
std::vector<Made> g_buffers;
std::vector<Init> g_inits;
void* create_buffer(void* device, void* desc) {
    g_buffers.push_back({device, *static_cast<Desc*>(desc)});
    return g_buffers.back().desc.size <= g_free ? &g_buffer : nullptr;
}
uintptr_t init_allocator(void* self, void* host, uint32_t size, uint32_t blocks) {
    g_inits.push_back({self, host, size, blocks});
    return 0x5151;
}

// ---- kiln.hooks and Kiln's table ----
constexpr uintptr_t kBufferReturn = 0x1234, kAllocatorReturn = 0x2345, kOther = 0x5678;
uintptr_t g_caller = 0;
void* g_buffer_handler = nullptr;
void* g_init_handler = nullptr;
int g_installs = 0, g_revoked = 0, g_reads = 0, g_writes = 0;
bool g_refuse_buffer = false, g_refuse_init = false, g_no_feature = false, g_no_use = false;
uintptr_t g_unreadable = 0;
std::vector<std::string> g_installed;

std::string str(KilnStr s) { return {s.ptr, s.len}; }
KilnResult KILN_CALL h_read(uintptr_t a, void* out, size_t n) {
    ++g_reads;
    if (a == g_unreadable) return KILN_ERR_NOT_FOUND;
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return KILN_OK;
}
KilnResult KILN_CALL h_write(uintptr_t, const void*, size_t) { return ++g_writes, KILN_ERR_UNAVAILABLE; }
KilnResult KILN_CALL h_raw_detour(KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) {
    const bool buffer = target == reinterpret_cast<uintptr_t>(&create_buffer);
    check(buffer || target == reinterpret_cast<uintptr_t>(&init_allocator), "only the two functions of the store are hooked");
    if (buffer ? g_refuse_buffer : g_refuse_init) return KILN_ERR_UNAVAILABLE;
    ++g_installs;
    g_installed.push_back(buffer ? "buffer" : "allocator");
    (buffer ? g_buffer_handler : g_init_handler) = fn;
    *original = reinterpret_cast<void*>(target), *out = buffer ? 7 : 8;
    return KILN_OK;
}
KilnResult KILN_CALL h_revoke(KilnHandle h) {
    ++g_revoked;
    (h == 7 ? g_buffer_handler : g_init_handler) = nullptr;
    return KILN_OK;
}
uintptr_t KILN_CALL h_caller(KilnHandle h) { return h == 7 || h == 8 ? g_caller : 0; }
KilnHooksApi g_hooks_table{};
const void* KILN_CALL k_service(KilnStr name, uint32_t) { return str(name) == KILN_HOOKS_SERVICE ? &g_hooks_table : nullptr; }
bool KILN_CALL k_feature(KilnStr name) {
    return str(name) == "vfx.data_store" ? !g_no_feature : str(name) == "vfx.data_use" && !g_no_use;
}
KilnResult KILN_CALL k_symbol(KilnStr name, uintptr_t* out) {
    const std::map<std::string, uintptr_t> symbols = {{"vfx/GpuBufferCreate", reinterpret_cast<uintptr_t>(&create_buffer)},
        {"vfx/OffsetAllocatorInit", reinterpret_cast<uintptr_t>(&init_allocator)}, {"vfx/DataStoreBufferReturn", kBufferReturn},
        {"vfx/DataStoreAllocatorReturn", kAllocatorReturn}};
    const auto it = symbols.find(str(name));
    return it == symbols.end() ? KILN_ERR_NOT_FOUND : (*out = it->second, KILN_OK);
}
KilnApi g_api{};
uint32_t g_places = 2048;  // the places of the game's VFX table (expand_runtime.h places)
uint32_t table_places() { return g_places; }

void start() {
    g_hooks_table.header = {sizeof(KilnHooksApi), KILN_HOOKS_VERSION};
    g_hooks_table.read = &h_read, g_hooks_table.write = &h_write, g_hooks_table.raw_detour = &h_raw_detour, g_hooks_table.caller = &h_caller;
    g_hooks_table.revoke = &h_revoke;
    g_api.size = sizeof g_api;
    g_api.service = &k_service, g_api.feature = &k_feature, g_api.symbol = &k_symbol;
    g_free = 64 * 1024 * KiB;
    ds::start(&g_api, 1, &table_places);
}

// The game makes its store's buffer from `from`: through Kiln's handler where it is hooked. The descriptor must be the caller's own after.
void* game_makes(uintptr_t from = kBufferReturn, uint64_t size = 0x80000) {
    Desc desc;
    std::memset(&desc, 0xa5, sizeof desc);
    desc.size = size, desc.usage = 3;
    const Desc was = desc;
    g_caller = from;
    void* buffer = g_buffer_handler ? reinterpret_cast<void* (*)(void*, void*)>(g_buffer_handler)(&g_device, &desc)
                                    : create_buffer(&g_device, &desc);
    check(!std::memcmp(&desc, &was, sizeof desc), "the caller's descriptor is its own again");
    return buffer;
}
void game_inits(uintptr_t from = kAllocatorReturn, uint32_t size = 0x80000, uint32_t blocks = 0x800) {
    g_caller = from;
    const uintptr_t r = g_init_handler
                            ? reinterpret_cast<uintptr_t (*)(void*, void*, uint32_t, uint32_t)>(g_init_handler)(&g_allocator, &g_host, size, blocks)
                            : init_allocator(&g_allocator, &g_host, size, blocks);
    check(r == 0x5151 && g_inits.back().self == &g_allocator && g_inits.back().host == &g_host, "the init's other arguments and result pass through");
    check(g_inits.back().blocks == (g_inits.back().size > size ? g_places : blocks), "a block for each place of the table, but only in a store that is bigger");
}
// The plan never says more blocks than the allocator got, however the store ended up the game's.
void check_plan() {
    const ds::Plan p = ds::current_plan();
    check(p.state == ds::State::grown ? p.blocks == g_places : p.blocks == ds::kGameBlocks && p.size == ds::kGameSize, "the plan is what the game has");
}
// The whole of the game's setup: the buffer, then the allocator of its size.
void game_starts() {
    game_makes();
    game_inits();
}
// The allocator is never larger than the buffer it hands out blocks of (the last of each call).
void check_fits() {
    check(!g_inits.empty() && !g_buffers.empty() && g_inits.back().size <= g_buffers.back().desc.size, "the allocator is not larger than the buffer");
}

std::vector<ds::Effect> effects(uint32_t bytes = 424288) { return {{"More Spells", "a", bytes}}; }

// ---- the cases ----
void without_mods() {
    start();
    check(ds::hold_limit() == 128 * KiB, "no mod effects: at most 128 KiB of the game's are held");
    ds::set_mods({});
    game_starts();
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x80000 && g_inits.size() == 1 && g_inits[0].size == 0x80000, "the game's own numbers");
    check(!g_installs && !g_reads && g_said.empty(), "nothing hooked, read or said");
}
void with_mods() {
    start();
    ds::set_mods(effects());
    check(g_installs == 2 && g_installed == (std::vector<std::string>{"allocator", "buffer"}), "both hooked once, the allocator's first");
    game_makes(kOther);
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x80000 && g_buffers[0].device == &g_device, "another caller's buffer is made as it was");
    game_inits(kOther);
    check(g_inits.back().size == 0x80000, "and another caller's allocator");
    game_makes();
    check(g_buffers.size() == 2 && g_buffers[1].desc.size == 1024 * KiB && g_buffers[1].desc.usage == 3, "the store's buffer is bigger, nothing else changes");
    game_inits();
    check(g_inits.back().size == 1024 * KiB, "the allocator gets the same number");
    check_fits();
    check(said(KILN_LOG_INFO, "and 414 KiB of mods (More Spells 414) in a store of 1024 KiB"), "the boot line");
    check(ds::hold_limit() == 512 * KiB && ds::current_plan().state == ds::State::grown && !g_writes, "what was added may be held; no raw writes");
    game_inits();
    check(g_inits.back().size == 0x80000, "once: a later allocator of the same caller is the game's");
    check(ds::hold_limit() == 128 * KiB && said(KILN_LOG_WARN, "can't enlarge"), "and the store counts as the game's then");
}
void refused() {
    start();
    ds::set_mods(effects());
    g_free = 512 * KiB;
    check(game_makes() == &g_buffer && g_buffers.size() == 2 && g_buffers[0].desc.size == 1024 * KiB && g_buffers[1].desc.size == 0x80000,
          "the device refuses: once more, with the game's size");
    game_inits();
    check(g_inits.back().size == 0x80000, "and the allocator has it too");
    check_fits();
    check(said(KILN_LOG_WARN, "could not make a store of 1024 KiB: it has its own 512 KiB") && ds::hold_limit() == 128 * KiB, "said, and at most 128 KiB held");
}
void textures_do_not_fit() {
    g_textures_fit = false;
    start();
    ds::set_mods(effects());
    game_starts();
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x80000 && g_inits.back().size == 0x80000, "the store is the game's, buffer and allocator");
    check(said(KILN_LOG_WARN, "do not all fit their pool") && ds::hold_limit() == 0, "said, and nothing is held");
}
void other_size() {
    start();
    ds::set_mods(effects());
    game_makes(kBufferReturn, 0x100000);
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x100000, "a size that is not the store's: left alone");
    game_inits();
    check(g_inits.back().size == 0x80000, "and the allocator");
    check(said(KILN_LOG_WARN, "does not read as expected") && ds::hold_limit() == 128 * KiB && g_said.size() == 1, "said once, and at most 128 KiB held");
}
void unreadable() {
    start();
    ds::set_mods(effects());
    Desc desc{};
    desc.size = 0x80000;
    g_caller = kBufferReturn, g_unreadable = reinterpret_cast<uintptr_t>(&desc);
    reinterpret_cast<void* (*)(void*, void*)>(g_buffer_handler)(&g_device, &desc);
    game_inits();
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x80000 && g_inits.back().size == 0x80000, "a descriptor that does not read: the game's own");
    check(said(KILN_LOG_WARN, "does not read as expected"), "said");
}
void allocator_without_buffer() {
    start();
    ds::set_mods(effects());
    game_inits();
    check(g_inits.back().size == 0x80000, "the buffer was not grown: the allocator is not either");
}
void allocator_with_other_numbers() {
    start();
    ds::set_mods(effects());
    game_makes();
    game_inits(kAllocatorReturn, 0x80000, 0x400);
    check(g_inits.back().size == 0x80000 && g_inits.back().blocks == 0x400, "other blocks than expected: the allocator is left alone");
    check(said(KILN_LOG_WARN, "can't enlarge") && ds::hold_limit() == 128 * KiB, "the buffer is bigger but the store is the game's: at most 128 KiB");
    game_inits();
    check(g_inits.back().size == 0x80000, "and the number is not used later");
}
void allocator_never_comes() {
    start();
    ds::set_mods(effects());
    game_makes();
    check(ds::hold_limit() == 128 * KiB && said(KILN_LOG_WARN, "can't enlarge"), "the allocator never got the number: the store is the game's");
    g_said.clear();
    check(ds::hold_limit() == 128 * KiB && g_said.empty(), "said once");
}
// The size of a buffer whose allocator never came must not reach the allocator of a later, smaller buffer.
void leftover_other_size() {
    start();
    ds::set_mods(effects());
    game_makes();
    game_makes(kBufferReturn, 0x40000);
    game_inits();
    check(g_inits.back().size == 0x80000, "a second buffer that does not read as expected: the first one's size is forgotten");
    check(ds::hold_limit() == 128 * KiB, "at most 128 KiB");
}
void leftover_taken_back() {
    start();
    ds::set_mods(effects());
    game_makes();
    ds::set_mods({});
    game_starts();
    check_fits();
    check(g_buffers.back().desc.size == 0x80000 && g_inits.back().size == 0x80000, "a second store without mods: the game's own, buffer and allocator");
    ds::set_mods(effects());
    check(ds::hold_limit() == 128 * KiB && said(KILN_LOG_WARN, "made its store without Kiln"), "effects that come after it: at most 128 KiB");
}
void leftover_refused() {
    start();
    ds::set_mods(effects());
    game_makes();
    g_free = 512 * KiB;
    game_starts();
    check_fits();
    check(g_inits.back().size == 0x80000 && ds::hold_limit() == 128 * KiB, "a second store the device refuses: the game's own");
}
void no_buffer_at_all() {
    start();
    ds::set_mods(effects());
    g_free = 0;
    check(!game_makes() && g_buffers.size() == 2, "the device refuses both: the game gets its null");
    game_inits();
    check(g_inits.back().size == 0x80000 && ds::hold_limit() == 128 * KiB, "and its own allocator");
}
void second_store() {
    start();
    ds::set_mods(effects());
    game_starts();
    game_starts();
    check_fits();
    check(g_buffers.back().desc.size == 1024 * KiB && g_inits.back().size == 1024 * KiB && ds::hold_limit() == 512 * KiB, "a second store grows as the first");
}
void another_thread() {
    start();
    ds::set_mods(effects());
    game_makes();
    std::thread([] { game_inits(); }).join();
    check(g_inits.back().size == 0x80000, "an allocator of another thread is not this buffer's");
    game_inits();
    check(g_inits.back().size == 0x80000 && ds::hold_limit() == 128 * KiB, "and the number is gone: the store is the game's");
}
void buffer_hook_refused() {
    g_refuse_buffer = true;
    start();
    ds::set_mods(effects());
    game_starts();
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 0x80000 && g_inits.back().size == 0x80000, "no hook on the buffer: nothing is changed");
    check(g_revoked == 1 && g_init_handler == nullptr, "and the other hook is taken out again");
    check(said(KILN_LOG_WARN, "can't enlarge the game's store in this start") && ds::hold_limit() == 128 * KiB, "said, and at most 128 KiB held");
}
void allocator_hook_refused() {
    g_refuse_init = true;
    start();
    ds::set_mods(effects());
    game_starts();
    check(!g_installs && g_buffers[0].desc.size == 0x80000 && g_inits.back().size == 0x80000, "no hook on the allocator: the buffer is not hooked");
    check(said(KILN_LOG_WARN, "can't enlarge the game's store in this start") && ds::hold_limit() == 128 * KiB, "said");
}
void unknown_build() {
    g_no_feature = true;
    start();
    ds::set_mods(effects());
    game_starts();
    check(!g_installs && g_buffers[0].desc.size == 0x80000 && said(KILN_LOG_WARN, "can't enlarge the game's store in this start"),
          "a build without the signatures: not hooked, said");
    check(ds::hold_limit() == 128 * KiB, "at most 128 KiB");
}
void no_use_reads() {
    g_no_use = true;
    start();
    ds::set_mods(effects());
    check(g_installs == 2 && times("Kiln does not say when effects are ready") == 1, "without the reads the store still grows, and it is said once");
    game_starts();
    check(g_inits.back().size == 1024 * KiB, "grown");
}
void never_seen() {
    start();
    ds::set_mods(effects());
    check(ds::hold_limit() == 128 * KiB && said(KILN_LOG_WARN, "made its store without Kiln"), "a world runs and the store never came by: said");
    g_said.clear();
    check(ds::hold_limit() == 128 * KiB && g_said.empty(), "once");
}
void taken_back() {
    start();
    ds::set_mods(effects());
    ds::set_mods({});
    game_starts();
    check(g_buffers[0].desc.size == 0x80000 && g_inits.back().size == 0x80000 && g_said.empty() && ds::hold_limit() == 128 * KiB,
          "a build taken back: the game's own store, nothing said");
    ds::set_mods(effects());
    check(g_installs == 2, "built again: still one pair of hooks");
    game_starts();
    check(g_buffers.back().desc.size == 1024 * KiB && g_inits.back().size == 1024 * KiB, "and the bigger store");
}

// Kiln made the VFX table for 4,096: the store's allocator has 2,048 blocks, one per loaded effect, and Kiln holds up to 2,485 mod
// effects. Without a block for each place nothing else, the game's own effects included, could load any more.
void larger_table() {
    g_places = 4096;
    start();
    ds::set_mods(effects());
    game_starts();
    check(g_inits.back().size == 1024 * KiB && g_inits.back().blocks == 0x1000, "4,096 places: the grown store has a block for each");
    check(said(KILN_LOG_INFO, "in a store of 1024 KiB with room for 4096 effects at once"), "said");
    check_fits();
}
void larger_table_store_not_grown() {
    g_places = 4096;
    g_textures_fit = false;
    start();
    ds::set_mods(effects());
    game_starts();
    check(g_inits.back().size == 0x80000 && g_inits.back().blocks == 0x800, "the store is the game's: its blocks too");
}
void larger_table_refused() {
    g_places = 4096;
    start();
    ds::set_mods(effects());
    g_free = 512 * KiB;
    game_starts();
    check(g_inits.back().size == 0x80000 && g_inits.back().blocks == 0x800, "the device refuses the larger buffer: the game's numbers");
}
void copied_effect_only() {
    start();
    ds::set_mods({});
    check(g_installed.empty(), "no hooks before any cooked or copied effect");
    ds::add_effect({"example", "copy-guid-1", 400 * KiB});
    check(g_installed.size() == 2, "add_effect installs both data store hooks");
    ds::set_mods({});  // cooked-effect clear must not wipe boot-copied effects
    game_starts();
    check(g_buffers.size() == 1 && g_buffers[0].desc.size == 1024 * KiB && g_inits.back().size == 1024 * KiB,
          "copied effect grows the data store buffer and allocator");
    check(ds::hold_limit() == 512 * KiB, "hold_limit reflects grown store for copied effect");
    check_fits();
}

}  // namespace

namespace kvx::texpool {
bool hold_textures() { return g_textures_fit; }
}  // namespace kvx::texpool

void kvx::vlog(int level, const char* fmt, ...) {
    char text[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    g_said.emplace_back(level, text);
}

// Every case with the game's VFX table and with the larger one.
int main() {
    const std::pair<const char*, void (*)()> cases[] = {{"without mods", without_mods}, {"with mods", with_mods}, {"refused", refused},
        {"textures do not fit", textures_do_not_fit}, {"other size", other_size}, {"unreadable", unreadable},
        {"allocator without buffer", allocator_without_buffer}, {"allocator with other numbers", allocator_with_other_numbers},
        {"allocator never comes", allocator_never_comes}, {"leftover, other size", leftover_other_size},
        {"leftover, taken back", leftover_taken_back}, {"leftover, refused", leftover_refused}, {"no buffer at all", no_buffer_at_all},
        {"second store", second_store}, {"another thread", another_thread}, {"buffer hook refused", buffer_hook_refused},
        {"allocator hook refused", allocator_hook_refused}, {"unknown build", unknown_build}, {"no use reads", no_use_reads},
        {"never seen", never_seen}, {"taken back", taken_back}, {"larger table", larger_table},
        {"larger table, store not grown", larger_table_store_not_grown}, {"larger table, refused", larger_table_refused},
        {"copied effect only", copied_effect_only}};
    int failed = 0;
    for (const uint32_t places : {2048u, 4096u}) {
        for (const auto& [name, run] : cases) {
            std::printf("-- %s (a table of %u)\n", name, places);
            std::fflush(stdout);
            const pid_t child = fork();
            if (!child) {
                g_places = places;
                run();
                check_plan();
                std::fflush(stdout);
                _exit(g_failed != 0);
            }
            int status = 1;
            if (child < 0 || waitpid(child, &status, 0) != child || status) ++failed, std::printf("FAIL %s: status %d\n", name, status);
        }
    }
    std::printf("data-store-hook-test: %s\n", failed ? "FAILED" : "all passed");
    return failed ? 1 : 0;
}
