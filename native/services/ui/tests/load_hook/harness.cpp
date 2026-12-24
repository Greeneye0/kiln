// SPDX-License-Identifier: MIT
// ui-load-hook-test.exe: kiln.ui's hook on LoadLibraryExW (load_hook.h, the lines ui.cpp runs) in a Windows process,
// as a rule under Wine: no game, no display. Run by native/services/ui/tests/test-load-hook-wine.sh; the libraries it loads are
// fixture.cpp's, beside this exe. With the argument "vulkan-loader" (the script's second run, a real Vulkan loader as the
// prefix's vulkan-1.dll) only the two Vulkan checks on it run. Checks:
//   - the hook goes in and the original is known (that it is published before the hook is enabled is the order of
//     the lines in load_hook::install; nothing here runs a load in between);
//   - a load gives its module and its "loaded" call runs on the loading thread;
//   - a load that fails gives null and the caller's last error, and no "loaded" call;
//   - a load in progress does not hold up another thread's call (GitHub PR 27): one thread's load sits in a DllMain
//     that waits for the test; a second thread's call must return meanwhile. With the original called under the
//     hook's mutex (SafetyHookInline::call), the second call waited until the DllMain gave up after 5 s; in the game
//     the two waited for each other for good;
//   - a load made from a DllMain (the loader lock held) goes through the detour and works;
//   - eight threads loading and freeing at once: every load gives the module, every one is counted;
//   - on Windows and an ordinary Wine a load through LoadLibraryW or LoadLibraryA reaches that one hook and is told once,
//     so install() hooked nothing else; a load that passes the hook by is found out (reaches_hook);
//   - the hooks on LoadLibraryW and LoadLibraryA (CrossOver, GitHub PR 413), put in by hand here: the same checks for a
//     load through each of the two;
//   - vk_resolvers.h: this Wine's vkGetInstanceProcAddr hands out what vulkan-1.dll exports, and a library that does not
//     (this exe plays one) is recognised, also when the library with the code is loaded only by the lookup itself, as
//     vulkan-1.dll loads winevulkan.dll (GitHub PR 413);
//   - a real Vulkan loader (a stand-in here; the Khronos loader in the second run) is told from Wine's own vulkan-1.dll
//     although its resolver hands out its export for vkCreateInstance;
//   - with a Vulkan driver (lavapipe will do): a device's swapchain functions are the exports under Wine's own
//     vulkan-1.dll and not under a real loader, which is why the hooks on the exports are not enough there; and a hook on
//     the loader's vkGetDeviceProcAddr, as Kiln makes it, sees them being asked for.
// Lines: "PASS ...", "FAIL ...". Exit code 0 = no FAIL.
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <string>
#include <thread>
#include <vector>

#define VK_NO_PROTOTYPES
#include <vulkan/vulkan.h>

#include "load_hook.h"
#include "vk_resolvers.h"

// This exe as a winevulkan.dll whose resolver does not hand out the exported function (vk_resolvers.h look_up).
extern "C" {
int kiln_test_behind_the_export() { return 2; }
__declspec(dllexport) int vkCreateInstance() { return 1; }
__declspec(dllexport) void* WINAPI vkGetInstanceProcAddr(void*, const char* name) {
    return std::strcmp(name, "vkCreateInstance") == 0 ? reinterpret_cast<void*>(&kiln_test_behind_the_export) : nullptr;
}
}

namespace {

int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_failed;
}

// The "loaded" calls: all of them, and this thread's. A load can bring further loads with it (the library's run-time
// start-up asks for others), so the checks ask for "at least", per thread.
std::atomic<int> g_loaded_calls{0};
thread_local int t_loaded_calls = 0;

// A file beside this exe.
std::wstring beside(const wchar_t* name) {
    wchar_t path[MAX_PATH];
    GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring s(path);
    s.resize(s.find_last_of(L"\\/") + 1);
    return s + name;
}

// A load through LoadLibraryW, and one through LoadLibraryA (the path in the process's code page), as the game makes them.
HMODULE load_w(const std::wstring& path) { return LoadLibraryW(path.c_str()); }
HMODULE load_a(const std::wstring& path) {
    char narrow[MAX_PATH * 2] = "";
    WideCharToMultiByte(CP_ACP, 0, path.c_str(), -1, narrow, sizeof narrow, nullptr, nullptr);
    return LoadLibraryA(narrow);
}
// A call of each that fails on its argument, before the loader's lock: no name; a name no Windows string can hold.
HMODULE refused_w() { return LoadLibraryW(nullptr); }
HMODULE refused_a() {
    static const std::string long_name(40000, 'k');
    return LoadLibraryA(long_name.c_str());
}

// The blocker library's two events for one load of it: their names are new each time, so another run of the test in the
// same session never finds them (an event already set would let the blocker pass at once, and the check prove nothing).
struct Block {
    HANDLE in = nullptr, release = nullptr;
    bool fresh = false;
    Block() {
        static int count = 0;
        wchar_t run[64], name[128];
        std::swprintf(run, 64, L"%lu-%llu-%d", GetCurrentProcessId(), GetTickCount64(), ++count);
        SetEnvironmentVariableW(L"KILN_LOAD_HOOK_RUN", run);
        std::swprintf(name, 128, L"Local\\kiln-load-hook-in-%ls", run);
        in = CreateEventW(nullptr, TRUE, FALSE, name);
        fresh = in && GetLastError() != ERROR_ALREADY_EXISTS;
        std::swprintf(name, 128, L"Local\\kiln-load-hook-release-%ls", run);
        release = CreateEventW(nullptr, TRUE, FALSE, name);
        fresh = fresh && release && GetLastError() != ERROR_ALREADY_EXISTS;
    }
    ~Block() {
        if (in) CloseHandle(in);
        if (release) CloseHandle(release);
    }
};

// A load in progress does not hold up another thread's call: `load` of the blocker library on a second thread, whose
// DllMain waits for this one (5 s at most), and meanwhile `refused` here, a call that needs no loader lock.
template <typename Load, typename Refused>
void other_thread_does_not_wait(const std::wstring& blocker, Load load, Refused refused) {
    Block block;
    check(block.fresh, "the load's two events are new");
    HMODULE blocked = nullptr;
    std::atomic<DWORD> blocked_ms{0};
    std::atomic<bool> first_done{false};
    std::thread first([&] {
        const ULONGLONG t = GetTickCount64();
        blocked = load(blocker);
        blocked_ms = static_cast<DWORD>(GetTickCount64() - t);
        first_done = true;
    });
    check(WaitForSingleObject(block.in, 20000) == WAIT_OBJECT_0, "the first thread's load is inside the library's DllMain");
    const ULONGLONG t = GetTickCount64();
    SetLastError(0);
    const HMODULE none = refused();
    const DWORD error = GetLastError();
    const DWORD second_ms = static_cast<DWORD>(GetTickCount64() - t);
    Sleep(200);  // a DllMain that does not wait is long done by now
    const bool still_loading = !first_done;
    SetEvent(block.release);
    first.join();
    std::printf("INFO the second thread's call took %lu ms (error %lu), the first thread's load %lu ms\n", second_ms, error,
                blocked_ms.load());
    check(!none && error != 0, "the second thread's call gave its own result");
    check(second_ms < 2000, "the second thread's call returned while the first load was in progress");
    check(still_loading, "the first load was still in its DllMain then (the library did wait for the test)");
    check(blocked != nullptr && blocked_ms < 4500, "the first load ended when the test let it (not by its 5 s limit)");
    if (blocked) FreeLibrary(blocked);  // the next load of it runs its DllMain again
}

// The last error of a load of a library that is not there, as this system gives it before any hook (main).
constexpr const wchar_t* kMissing = L"kiln-no-such-library-27.dll";
DWORD g_missing_error = 0;

// `load` of a library that is there and of one that is not.
template <typename Load>
void load_and_fail(const std::wstring& plain, Load load) {
    int before = t_loaded_calls;
    HMODULE m = load(plain);
    check(m != nullptr && GetModuleHandleW(L"ui-load-hook-plain.dll") == m, "a load gives its module");
    check(t_loaded_calls > before, "its loaded call ran on the loading thread");
    if (m) FreeLibrary(m);
    before = t_loaded_calls;
    SetLastError(0);
    m = load(kMissing);
    const DWORD error = GetLastError();
    check(!m && error == g_missing_error, "a library that is not there: null and the system's own error");
    check(t_loaded_calls == before, "no loaded call after a load that failed");
}

// What Kiln adds under a real loader: a hook on its export vkGetDeviceProcAddr. This one only counts.
SafetyHookInline g_gdpa;
int g_asked = 0;
PFN_vkVoidFunction VKAPI_CALL counting_gdpa(VkDevice device, const char* name) {
    ++g_asked;
    return g_gdpa.call<PFN_vkVoidFunction>(device, name);
}

// A device's two swapchain functions by vkGetDeviceProcAddr, as the game takes them, against vulkan-1.dll's exports,
// where Kiln's hooks are: the same under Wine's own vulkan-1.dll, others under a real loader. Says so and checks nothing
// without a Vulkan driver or without the swapchain extension.
void device_functions(HMODULE vulkan, bool exported_ones) {
    const auto exported = [&](const char* name) { return reinterpret_cast<void*>(GetProcAddress(vulkan, name)); };
    if (!exported_ones) g_gdpa = safetyhook::create_inline(exported("vkGetDeviceProcAddr"), reinterpret_cast<void*>(&counting_gdpa));
    const auto gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(exported("vkGetInstanceProcAddr"));
    const auto create_instance = reinterpret_cast<PFN_vkCreateInstance>(gipa(nullptr, "vkCreateInstance"));
    const char* const surface = VK_KHR_SURFACE_EXTENSION_NAME;
    VkApplicationInfo app{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    app.apiVersion = VK_API_VERSION_1_1;
    VkInstanceCreateInfo ici{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    ici.pApplicationInfo = &app;
    ici.enabledExtensionCount = 1;
    ici.ppEnabledExtensionNames = &surface;
    VkInstance instance = VK_NULL_HANDLE;
    const VkResult made = create_instance(&ici, nullptr, &instance);
    if (made != VK_SUCCESS) {
        std::printf("INFO no Vulkan driver here (vkCreateInstance: %d): a device's functions are not checked\n", made);
        return;
    }
#define INSTANCE_FN(n) const auto n = reinterpret_cast<PFN_##n>(gipa(instance, #n))
    INSTANCE_FN(vkDestroyInstance);
    INSTANCE_FN(vkEnumeratePhysicalDevices);
    INSTANCE_FN(vkCreateDevice);
    INSTANCE_FN(vkGetDeviceProcAddr);
#undef INSTANCE_FN
    uint32_t count = 1;
    VkPhysicalDevice physical = VK_NULL_HANDLE;
    vkEnumeratePhysicalDevices(instance, &count, &physical);
    const float priority = 1.0f;
    VkDeviceQueueCreateInfo queue{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    queue.queueCount = 1;
    queue.pQueuePriorities = &priority;
    const char* const swapchain = VK_KHR_SWAPCHAIN_EXTENSION_NAME;
    VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
    dci.queueCreateInfoCount = 1;
    dci.pQueueCreateInfos = &queue;
    dci.enabledExtensionCount = 1;
    dci.ppEnabledExtensionNames = &swapchain;
    VkDevice device = VK_NULL_HANDLE;
    const VkResult got = physical ? vkCreateDevice(physical, &dci, nullptr, &device) : VK_ERROR_INITIALIZATION_FAILED;
    if (got != VK_SUCCESS) {
        std::printf("INFO no Vulkan device with a swapchain here (%d): its functions are not checked\n", got);
        vkDestroyInstance(instance, nullptr);
        return;
    }
    for (const char* name : {"vkCreateSwapchainKHR", "vkQueuePresentKHR"}) {
        void* const handed = reinterpret_cast<void*>(vkGetDeviceProcAddr(device, name));
        std::printf("INFO %s: the device's %p, exported %p\n", name, handed, exported(name));
        check(handed && (handed == exported(name)) == exported_ones,
              exported_ones ? "the device's function is the export: a hook on the export sees the game's calls"
                            : "the device's function is not the export: a hook on the export misses the game's calls");
    }
    if (!exported_ones) check(g_asked == 2, "a hook on the export vkGetDeviceProcAddr sees the game ask for both");
    reinterpret_cast<PFN_vkDestroyDevice>(vkGetDeviceProcAddr(device, "vkDestroyDevice"))(device, nullptr);
    vkDestroyInstance(instance, nullptr);
}

// The second run: vulkan-1.dll is a real Vulkan loader, loaded as the game loads it.
int real_loader() {
    using namespace kui;
    const HMODULE vulkan = LoadLibraryW(L"vulkan-1.dll");
    check(vulkan != nullptr, "the real loader loads");
    if (vulkan) {
        const vk_hooks::HandedOut h = vk_hooks::look_up(vulkan, L"winevulkan.dll");
        std::printf("INFO real loader at %p: vkCreateInstance exported at %p, resolved to %p\n",
                    static_cast<void*>(vulkan), h.exported, h.resolved);
        check(h.exported && h.exported == h.resolved, "its resolver hands out its export for vkCreateInstance");
        check(h.way == vk_hooks::WineVulkan::loader, "a real Vulkan loader is recognised: the resolvers are hooked");
        device_functions(vulkan, false);
    }
    std::printf("%s: %d failed\n", g_failed ? "FAILED" : "ok", g_failed);
    return g_failed ? 1 : 0;
}

}  // namespace

int main(int argc, char** argv) {
    using namespace kui;
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    if (argc > 1 && std::strcmp(argv[1], "vulkan-loader") == 0) return real_loader();
    const std::wstring plain = beside(L"ui-load-hook-plain.dll");
    const std::wstring blocker = beside(L"ui-load-hook-blocker.dll");
    const std::wstring nested = beside(L"ui-load-hook-nested.dll");
    SetLastError(0);
    HMODULE none = LoadLibraryExW(kMissing, nullptr, 0);
    g_missing_error = GetLastError();
    std::printf("INFO without a hook, a library that is not there: error %lu\n", g_missing_error);
    check(!none && g_missing_error != 0, "without a hook: null and an error");

    check(load_hook::install([] {
              ++g_loaded_calls;
              ++t_loaded_calls;
          }),
          "LoadLibraryExW is hooked");
    check(load_hook::g_original.load() != nullptr, "the original is published");

    // ---- a load, and loads that fail ----
    HMODULE m = LoadLibraryExW(plain.c_str(), nullptr, 0);
    check(m != nullptr && GetModuleHandleW(L"ui-load-hook-plain.dll") == m, "a load gives its module");
    std::printf("INFO loaded calls after the first load: %d, %d on this thread\n", g_loaded_calls.load(), t_loaded_calls);
    check(t_loaded_calls >= 1 && g_loaded_calls == t_loaded_calls, "its loaded call ran on the loading thread");
    // the module is there already: these two load nothing else with them
    int before = t_loaded_calls;
    HMODULE w = load_w(plain);
    check(w == m && t_loaded_calls == before + 1, "a load through LoadLibraryW reaches the same hook: one loaded call");
    if (w) FreeLibrary(w);
    before = t_loaded_calls;
    HMODULE a = load_a(plain);
    check(a == m && t_loaded_calls == before + 1, "a load through LoadLibraryA reaches the same hook: one loaded call");
    if (a) FreeLibrary(a);
    before = t_loaded_calls;
    check(load_hook::w_reaches_hook() && load_hook::a_reaches_hook(), "Kiln's own question finds the same for both");
    check(t_loaded_calls == before, "and makes no loaded call");
    check(!load_hook::g_hook_w && !load_hook::g_hook_a && load_hook::g_seen_w == load_hook::Seen::through_ex_w &&
              load_hook::g_seen_a == load_hook::Seen::through_ex_w,
          "so LoadLibraryW and LoadLibraryA are not hooked");
    struct Name {
        USHORT length, room;
        const wchar_t* text;
    } kernel{24, 26, L"kernel32.dll"};
    const auto ldr_load = reinterpret_cast<LONG(NTAPI*)(LPCWSTR, ULONG*, const Name*, HMODULE*)>(
        reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "LdrLoadDll")));
    bool past = false;
    const bool reached = load_hook::reaches_hook([&] {
        HMODULE got = nullptr;
        if (ldr_load) ldr_load(nullptr, nullptr, &kernel, &got);
        past = got != nullptr;
        return got;
    });
    check(past && !reached, "a load that passes the hook by is found out");

    g_loaded_calls = 0;
    SetLastError(0);
    none = LoadLibraryExW(kMissing, nullptr, 0);
    DWORD error = GetLastError();
    check(!none && error == g_missing_error, "a library that is not there: null and the system's own error");
    SetLastError(0);
    none = LoadLibraryExW(nullptr, nullptr, 0);
    error = GetLastError();
    check(!none && error == ERROR_INVALID_PARAMETER, "no name: null and ERROR_INVALID_PARAMETER");
    check(g_loaded_calls == 0, "no loaded call after a load that failed");

    // ---- a load in progress does not hold up another thread's call ----
    const auto load_ex = [](const std::wstring& path) { return LoadLibraryExW(path.c_str(), nullptr, 0); };
    other_thread_does_not_wait(blocker, load_ex, [] { return LoadLibraryExW(nullptr, nullptr, 0); });

    // ---- a load from inside a DllMain ----
    if (m) FreeLibrary(m);  // the nested load is then a real load of the plain library
    before = t_loaded_calls;
    HMODULE outer = LoadLibraryExW(nested.c_str(), nullptr, 0);
    auto inner_loaded = outer ? reinterpret_cast<int (*)()>(GetProcAddress(outer, "kiln_fixture_inner_loaded")) : nullptr;
    check(outer && inner_loaded && inner_loaded() == 1, "a library whose DllMain loads a library: both loaded");
    std::printf("INFO loaded calls for the two: %d\n", t_loaded_calls - before);
    check(t_loaded_calls - before >= 2, "loaded calls for both, on the loading thread: the inner load's and the outer's");

    // ---- the hooks for a Wine whose LoadLibraryW and LoadLibraryA pass the first one by ----
    check(load_hook::hook_w() && load_hook::hook_a(), "LoadLibraryW and LoadLibraryA are hooked");
    std::printf("INFO through LoadLibraryW:\n");
    load_and_fail(plain, load_w);
    other_thread_does_not_wait(blocker, load_w, refused_w);
    std::printf("INFO through LoadLibraryA:\n");
    load_and_fail(plain, load_a);
    other_thread_does_not_wait(blocker, load_a, refused_a);

    // ---- many threads at once, through all three ----
    g_loaded_calls = 0;
    constexpr int kThreads = 8, kRounds = 200;
    std::atomic<int> bad{0};
    std::vector<std::thread> pool;
    for (int i = 0; i < kThreads; ++i) {
        pool.emplace_back([&] {
            for (int r = 0; r < kRounds; ++r) {
                HMODULE h = r % 3 == 0 ? LoadLibraryExW(plain.c_str(), nullptr, 0) : r % 3 == 1 ? load_w(plain) : load_a(plain);
                if (!h) ++bad;
                else FreeLibrary(h);
            }
        });
    }
    for (auto& th : pool) th.join();
    check(bad == 0, "1600 loads from eight threads: every one gave the module");
    check(g_loaded_calls >= kThreads * kRounds, "a loaded call for each of them");

    // ---- what vulkan-1.dll is ----
    using vk_hooks::WineVulkan;
    const HMODULE self = GetModuleHandleW(nullptr);
    vk_hooks::HandedOut h = vk_hooks::look_up(self, L"ui-load-hook-test.exe");
    check(h.exported && h.resolved && h.exported != h.resolved && h.way == WineVulkan::crossover,
          "a resolver that bypasses its library's export is recognised (CrossOver's way)");
    check(vk_hooks::look_up(self, L"kernel32.dll").way == WineVulkan::loader,
          "a function of some other module is not taken for CrossOver's");
    const HMODULE forwarder = LoadLibraryExW(beside(L"ui-load-hook-forwarder.dll").c_str(), nullptr, 0);
    check(forwarder && !GetModuleHandleW(L"ui-load-hook-code.dll"), "a library that only forwards is loaded without the one with the code");
    h = forwarder ? vk_hooks::look_up(forwarder, L"ui-load-hook-code.dll") : vk_hooks::HandedOut{};
    check(h.exported && h.resolved && h.exported != h.resolved && h.way == WineVulkan::crossover,
          "... and the bypass is recognised at the first lookup, which loads it");
    const HMODULE loader = LoadLibraryExW(beside(L"ui-load-hook-loader.dll").c_str(), nullptr, 0);
    h = loader ? vk_hooks::look_up(loader, L"winevulkan.dll") : vk_hooks::HandedOut{};
    check(h.exported && h.exported == h.resolved, "a stand-in for a real Vulkan loader hands out its own export");
    check(h.way == WineVulkan::loader, "... and is told from Wine's own vulkan-1.dll: the resolvers are hooked");
    if (HMODULE vulkan = LoadLibraryW(L"vulkan-1.dll")) {  // the game's own call
        h = vk_hooks::look_up(vulkan, L"winevulkan.dll");
        std::printf("INFO vkCreateInstance: exported at %p, resolved to %p\n", h.exported, h.resolved);
        check(h.exported && h.exported == h.resolved && h.way == WineVulkan::forwarder,
              "this system's vulkan-1.dll is Wine's own: the exports are hooked");
        device_functions(vulkan, true);
        FreeLibrary(vulkan);
    } else {
        std::printf("INFO no vulkan-1.dll here (error %lu): its resolver is not checked\n", GetLastError());
    }

    std::printf("%s: %d failed\n", g_failed ? "FAILED" : "ok", g_failed);
    return g_failed ? 1 : 0;
}
