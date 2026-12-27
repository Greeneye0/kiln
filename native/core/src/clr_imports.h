// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (import slots of Wine's own DLLs and of .NET's, through Win32 calls: no game memory or game function)
// Wine only: another tool's DLL beside the game under a system DLL's name (dbghelp.dll, version.dll, winmm.dll ...).
//
// The game imports dbghelp.dll by its bare name, so a file of that name in the game folder is the process's dbghelp.dll,
// for every later import by that name too. Such a file often has only the functions the game wants. Wine then fills a
// missing import with a stub that raises 0x80000100 when it is called; Windows' loader would refuse the importing DLL.
// Loading a .NET assembly makes Wine load its mscoree.dll, whose _CorValidateImage calls dbghelp's ImageNtHeader. With a
// dbghelp.dll that has only MiniDumpWriteDump that is the stub, .NET answers 0x8007013d and no C# mod runs (seen in
// Wine 11.23 with a DLL of that one export; a player's server under Wine 12.0-rc2 says the same). Windows' .NET asks
// dbghelp.dll for nothing: Windows is left alone.
//
// The game's import comes first, so no load order helps. Instead the importing DLL's own slots get the system's functions.
// The other tool's DLL stays loaded and keeps everything it does; no file changes.
#pragma once

#include <windows.h>
#include <psapi.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <memory>
#include <string>
#include <string_view>
#include <type_traits>
#include <vector>

namespace kiln::clr {

struct ReleaseLibrary { void operator()(HMODULE m) const { FreeLibrary(m); } };
using Library = std::unique_ptr<std::remove_pointer_t<HMODULE>, ReleaseLibrary>;

struct ForeignDll {
    Library module;  // keep the mapping alive while reading its version
    std::wstring name;
};

struct RepairedImport {
    std::wstring user, name;
    std::string function;
    bool done = false, restored = true;
};

inline std::wstring module_path(HMODULE m) {
    std::wstring p(32768, L'\0');
    const DWORD n = GetModuleFileNameW(m, p.data(), static_cast<DWORD>(p.size()));
    if (!n || n >= p.size()) return {};
    p.resize(n);
    return p;
}

inline std::wstring system_folder() {
    wchar_t dir[MAX_PATH + 1]{};
    const UINT n = GetSystemDirectoryW(dir, MAX_PATH);
    return n && n < MAX_PATH ? std::wstring(dir, n) + L"\\" : std::wstring();
}

inline bool under_folder(std::wstring_view path, std::wstring_view folder) {
    return !folder.empty() && path.size() > folder.size() && _wcsnicmp(path.data(), folder.data(), folder.size()) == 0;
}

// A lookup by name can search the disk under Wine when the DLL is absent. Take one in-memory snapshot
// instead. No file probes, DLL loads or import reads on the ordinary path. Keep graphics drivers and
// our own dinput8 out of this check.
inline std::vector<ForeignDll> foreign_system_dlls(std::wstring_view game) {
    std::vector<ForeignDll> out;
    if (game.empty()) return out;
    if (game.back() == L'\\') game.remove_suffix(1);
    HMODULE stack[512];
    HMODULE* modules = stack;
    DWORD bytes = 0;
    if (!K32EnumProcessModules(GetCurrentProcess(), stack, sizeof stack, &bytes)) return out;
    std::vector<HMODULE> more;
    if (bytes > sizeof stack) {
        more.resize(bytes / sizeof(HMODULE));
        modules = more.data();
        const DWORD cap = bytes;
        if (!K32EnumProcessModules(GetCurrentProcess(), modules, cap, &bytes)) return out;
        bytes = (std::min)(bytes, cap);
    }
    for (size_t i = 0; i < bytes / sizeof(HMODULE); ++i) {
        wchar_t path[MAX_PATH];
        const DWORD n = GetModuleFileNameW(modules[i], path, MAX_PATH);
        if (!n) continue;
        const auto long_path = n == MAX_PATH ? module_path(modules[i]) : std::wstring();
        const auto full = n == MAX_PATH ? std::wstring_view(long_path) : std::wstring_view(path, n);
        if (full.size() <= game.size() || full[game.size()] != L'\\' || !under_folder(full, game)) continue;
        const auto* name = full.data() + game.size() + 1;
        if (_wcsicmp(name, L"dbghelp.dll") && _wcsicmp(name, L"shlwapi.dll") && _wcsicmp(name, L"version.dll") &&
            _wcsicmp(name, L"winmm.dll") && _wcsicmp(name, L"dbgcore.dll")) continue;
        HMODULE m = nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(modules[i]), &m)) continue;
        Library hold(m);
        if (m == modules[i] && module_path(m) == full) out.push_back({std::move(hold), name});
    }
    return out;
}

// Wine ntdll/loader.c, allocate_stub on x64. Identify the loader's missing-function stub by the two pointers
// from this exact import descriptor and thunk. Forwarded exports, bound functions and even anonymous trampolines
// are left alone. Never search the stranger's export table or follow its forwarders. Unknown Wine layout: skip.
inline bool wine_missing_import(const void* target, const char* dll, const char* function) {
    MEMORY_BASIC_INFORMATION page{};
    if (!target || !VirtualQuery(target, &page, sizeof page) || page.State != MEM_COMMIT || page.Type != MEM_PRIVATE ||
        page.Protect != PAGE_EXECUTE_READWRITE) return false;
    unsigned char stub[36];
    SIZE_T read = 0;
    if (!ReadProcessMemory(GetCurrentProcess(), target, stub, sizeof stub, &read) || read != sizeof stub) return false;
    return stub[0] == 0x48 && stub[1] == 0xb9 && !std::memcmp(stub + 2, &dll, 8) &&
           stub[10] == 0x48 && stub[11] == 0xba && !std::memcmp(stub + 12, &function, 8) &&
           !std::memcmp(stub + 20, "\x4c\x8b\x04\x24\x48\xb8", 6) && stub[34] == 0xff && stub[35] == 0xe0;
}

// A system DLL can forward by name or number. Verify the actual destination and keep its reference for the
// process lifetime when we install its address. Temporary and rejected handles are released.
inline FARPROC system_function(const std::wstring& system, const std::wstring& dll, const char* function, Library& owner) {
    FARPROC proc = nullptr;
    Library source;
    if (!IS_INTRESOURCE(function) && _wcsicmp(dll.c_str(), L"dbghelp.dll") == 0) {
        // Wine's own dbghelp forwards these to ntdll. This also works with a native-only dbghelp override.
        for (const char* image : {"ImageNtHeader", "ImageRvaToVa", "ImageDirectoryEntryToData"}) {
            if (std::strcmp(function, image) != 0) continue;
            HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
            if (ntdll && !_wcsicmp(module_path(ntdll).c_str(), (system + L"ntdll.dll").c_str()))
                proc = GetProcAddress(ntdll, (std::string("Rtl") + image).c_str());
        }
    }
    if (!proc) {
        const std::wstring file = system + dll;
        source.reset(LoadLibraryExW(file.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH));
        if (!source || _wcsicmp(module_path(source.get()).c_str(), file.c_str())) return nullptr;
        proc = GetProcAddress(source.get(), function);
    }
    HMODULE target = nullptr;
    if (!proc || !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(proc), &target)) return nullptr;
    owner.reset(target);
    const auto path = module_path(target);
    MEMORY_BASIC_INFORMATION page{};
    if (!under_folder(path, system) || path.find_last_of(L'\\') + 1 != system.size() ||
        !VirtualQuery(reinterpret_cast<void*>(proc), &page, sizeof page) || page.AllocationBase != target ||
        page.State != MEM_COMMIT || (page.Protect & PAGE_GUARD) ||
        !(page.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY))) return nullptr;
    return proc;
}

inline void replace_stub(HMODULE user, void** slot, void* stub, FARPROC proc, RepairedImport& result) {
    MEMORY_BASIC_INFORMATION page{};
    if (!VirtualQuery(slot, &page, sizeof page) || page.AllocationBase != user || page.State != MEM_COMMIT ||
        (page.Protect != PAGE_READONLY && page.Protect != PAGE_READWRITE && page.Protect != PAGE_WRITECOPY)) return;
    DWORD old = 0, ignored = 0;
    if (!VirtualProtect(slot, sizeof *slot, PAGE_READWRITE, &old)) return;
    __try {
        result.done = InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(proc), stub) == stub;
    } __finally {
        result.restored = VirtualProtect(slot, sizeof *slot, old, &ignored) || VirtualProtect(slot, sizeof *slot, old, &ignored);
    }
}

// Only regular, named import tables with the original lookup thunks still present. Delay slots belong to
// the delay loader. A bound address is never interpreted as a name. Kiln builds for Windows x64 only.
inline void repair_imports(HMODULE user, const wchar_t* user_name, const ForeignDll& foreign, const std::wstring& system,
                           std::vector<RepairedImport>& out) {
    MODULEINFO info{};
    if (!K32GetModuleInformation(GetCurrentProcess(), user, &info, sizeof info) || info.lpBaseOfDll != user) return;
    auto* base = reinterpret_cast<uint8_t*>(user);
    const size_t size = info.SizeOfImage;
    const auto fits = [size](size_t at, size_t count) { return at < size && count <= size - at; };
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (!fits(0, sizeof *dos) || dos->e_magic != IMAGE_DOS_SIGNATURE || !fits(dos->e_lfanew, sizeof(IMAGE_NT_HEADERS64))) return;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || nt->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_IMPORT) return;
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || !fits(dir.VirtualAddress, dir.Size)) return;
    const auto* desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (size_t i = 0; i < dir.Size / sizeof *desc && desc[i].Name; ++i) {
        const auto& d = desc[i];
        if (!d.OriginalFirstThunk || !d.FirstThunk || d.OriginalFirstThunk == d.FirstThunk ||
            (d.OriginalFirstThunk | d.FirstThunk) % sizeof(void*) || !fits(d.Name, foreign.name.size() + 1)) continue;
        const char* from = reinterpret_cast<const char*>(base + d.Name);
        if (from[foreign.name.size()] || _wcsicmp(std::wstring(from, from + foreign.name.size()).c_str(), foreign.name.c_str())) continue;
        for (size_t a = d.OriginalFirstThunk, b = d.FirstThunk; fits(a, 8) && fits(b, 8); a += 8, b += 8) {
            const auto key = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + a)->u1.AddressOfData;
            if (!key) break;
            const bool number = IMAGE_SNAP_BY_ORDINAL64(key);
            if (!number && (!fits(key, 3) || !std::memchr(base + key + 2, 0, (std::min)(size - key - 2, size_t{512})))) break;
            const char* function = number ? MAKEINTRESOURCEA(IMAGE_ORDINAL64(key)) : reinterpret_cast<const char*>(base + key + 2);
            auto** slot = reinterpret_cast<void**>(base + b);
            void* const stub = *slot;
            if (!wine_missing_import(stub, from, function)) continue;
            RepairedImport r{user_name, foreign.name, number ? "#" + std::to_string(IMAGE_ORDINAL64(key)) : function};
            Library owner;
            if (const auto proc = system_function(system, foreign.name, function, owner)) {
                replace_stub(user, slot, stub, proc, r);
                if (r.done) owner.release();
            }
            out.push_back(std::move(r));
        }
    }
}

// Once on the boot thread outside the loader lock, before the first assembly. Never walk every DLL under
// system32 or kiln (that includes drivers and mods). A later load or a mod's own P/Invoke is out of scope.
inline std::vector<RepairedImport> repair_system_imports(const std::vector<ForeignDll>& foreign, const std::wstring& kiln) {
    std::vector<RepairedImport> out;
    if (foreign.empty()) return out;
    const std::wstring system = system_folder();
    if (system.empty()) return out;
    const auto repair = [&](HMODULE m, const wchar_t* name) {
        for (const ForeignDll& f : foreign) repair_imports(m, name, f, system, out);
    };
    // These two are imported by Wine's assembly validator. Load it early only when one of them is present.
    for (const auto& f : foreign) {
        if (_wcsicmp(f.name.c_str(), L"dbghelp.dll") && _wcsicmp(f.name.c_str(), L"shlwapi.dll")) continue;
        const auto path = system + L"mscoree.dll";
        Library validator(LoadLibraryExW(path.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH));
        if (validator && !_wcsicmp(module_path(validator.get()).c_str(), path.c_str())) {
            repair(validator.get(), L"mscoree.dll");
            if (!out.empty()) validator.release();  // keep the repaired import table for the first and later assemblies
        }
        break;
    }
    if (kiln.empty()) return out;
    const auto runtime = kiln + L"\\dotnet\\";
    for (const auto* name : {L"hostfxr.dll", L"hostpolicy.dll", L"coreclr.dll", L"clrjit.dll"}) {
        HMODULE m = nullptr;
        if (!GetModuleHandleExW(0, name, &m)) continue;
        Library hold(m);
        if (under_folder(module_path(m), runtime)) repair(m, name);
    }
    return out;
}

// A version block has a 16-bit length. Ignore corrupt or unreadable metadata.
inline std::string version_resource(HMODULE m) {
    try {
        const HRSRC at = FindResourceW(m, MAKEINTRESOURCEW(VS_VERSION_INFO), MAKEINTRESOURCEW(16) /* RT_VERSION */);
        const DWORD n = at ? SizeofResource(m, at) : 0;
        if (!n || n > 65536) return {};
        const HGLOBAL data = LoadResource(m, at);
        const void* bytes = data ? LockResource(data) : nullptr;
        MEMORY_BASIC_INFORMATION page{};
        if (!bytes || !VirtualQuery(bytes, &page, sizeof page) || page.AllocationBase != m ||
            n > page.RegionSize - (reinterpret_cast<uintptr_t>(bytes) - reinterpret_cast<uintptr_t>(page.BaseAddress))) return {};
        std::string value(n, '\0');
        SIZE_T got = 0;
        if (ReadProcessMemory(GetCurrentProcess(), bytes, value.data(), n, &got) && got == n) return value;
    } catch (...) {}  // /EHa: even a malformed resource tree must not stop startup
    return {};
}

}  // namespace kiln::clr
