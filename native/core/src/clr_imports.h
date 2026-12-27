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

#include <cstdint>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

namespace kiln::clr {

struct ForeignDll {
    HMODULE module = nullptr;
    std::wstring path, name;  // name: the file name as the loader has it
};

struct RepairedImport {
    std::wstring user, name;  // the DLL whose slot was repaired, and the foreign DLL's file name
    std::string function;     // "#12" for an import by number
    bool done = false;        // false: the system's function was not found either; the slot is as it was
};

inline std::wstring module_path(HMODULE m) {
    std::wstring p(32768, L'\0');
    p.resize(GetModuleFileNameW(m, p.data(), static_cast<DWORD>(p.size())));
    return p;
}

inline std::wstring system_folder() {
    wchar_t dir[MAX_PATH + 1]{};
    const UINT n = GetSystemDirectoryW(dir, MAX_PATH);
    return n && n < MAX_PATH ? std::wstring(dir, n) + L"\\" : std::wstring();
}

inline bool under_folder(const std::wstring& path, const std::wstring& folder) {
    return !folder.empty() && path.size() > folder.size() && _wcsnicmp(path.c_str(), folder.c_str(), folder.size()) == 0;
}

inline std::vector<HMODULE> loaded_modules() {
    std::vector<HMODULE> all(512);
    for (;;) {
        DWORD bytes = 0;
        const DWORD room = static_cast<DWORD>(all.size() * sizeof(HMODULE));
        if (!K32EnumProcessModules(GetCurrentProcess(), all.data(), room, &bytes)) return {};
        all.resize(bytes / sizeof(HMODULE));
        if (bytes <= room) return all;
    }
}

/// The loaded DLLs directly in `game` that have a system DLL's file name. dinput8.dll is left out: that is Kiln's own.
inline std::vector<ForeignDll> foreign_system_dlls(const std::wstring& game) {
    std::vector<ForeignDll> out;
    const std::wstring system = system_folder(), folder = game.empty() || game.back() == L'\\' ? game : game + L"\\";
    for (HMODULE m : loaded_modules()) {
        std::wstring path = module_path(m);
        const size_t slash = path.find_last_of(L'\\');
        if (slash == std::wstring::npos || slash + 1 != folder.size() || !under_folder(path, folder)) continue;
        std::wstring name = path.substr(slash + 1);
        if (_wcsicmp(name.c_str(), L"dinput8.dll") == 0) continue;
        if (GetFileAttributesW((system + name).c_str()) == INVALID_FILE_ATTRIBUTES) continue;
        out.push_back({m, std::move(path), std::move(name)});
    }
    return out;
}

/// The system's own function. Wine's dbghelp forwards its three Image* helpers to ntdll, so those come from there: no
/// second dbghelp.dll in the process, and it also works where the player's overrides keep Wine's own one from loading.
inline FARPROC system_function(const std::wstring& dll, const char* function) {
    if (reinterpret_cast<uintptr_t>(function) > 0xFFFF && _wcsicmp(dll.c_str(), L"dbghelp.dll") == 0)
        for (const char* image : {"ImageNtHeader", "ImageRvaToVa", "ImageDirectoryEntryToData"})
            if (std::strcmp(function, image) == 0)
                if (const auto f = GetProcAddress(GetModuleHandleW(L"ntdll.dll"), (std::string("Rtl") + image).c_str())) return f;
    const std::wstring file = system_folder() + dll;
    const HMODULE own = LoadLibraryExW(file.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    // never the other tool's again: a loader may hand out the loaded DLL of the same name
    return own && under_folder(module_path(own), system_folder()) ? GetProcAddress(own, function) : nullptr;
}

/// Gives `user`'s imports from `foreign` the system's functions: with `every` all of them, else only those `foreign` lacks.
inline void repair_imports(HMODULE user, const std::wstring& user_name, const ForeignDll& foreign, bool every,
                           std::vector<RepairedImport>& out) {
    auto* base = reinterpret_cast<uint8_t*>(user);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew);
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || !dir.Size) return;
    for (auto* d = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress); d->Name; ++d) {
        const std::string from = reinterpret_cast<const char*>(base + d->Name);
        if (!d->OriginalFirstThunk || _wcsicmp(std::wstring(from.begin(), from.end()).c_str(), foreign.name.c_str()) != 0) continue;
        const auto* names = reinterpret_cast<const IMAGE_THUNK_DATA*>(base + d->OriginalFirstThunk);
        auto* slots = reinterpret_cast<IMAGE_THUNK_DATA*>(base + d->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++slots) {
            const bool number = IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal);
            const char* function = number ? MAKEINTRESOURCEA(IMAGE_ORDINAL(names->u1.Ordinal))
                : reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData)->Name;
            HMODULE in = nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               reinterpret_cast<LPCWSTR>(slots->u1.Function), &in);
            // Wine's stub lies in no DLL. A slot that leads into another DLL already has a real function.
            const bool stub = !in && !GetProcAddress(foreign.module, function);
            if (!stub && !(every && in == foreign.module)) continue;
            RepairedImport r{user_name, foreign.name, number ? "#" + std::to_string(IMAGE_ORDINAL(names->u1.Ordinal)) : function};
            DWORD old = 0;
            if (const auto own = system_function(foreign.name, function);
                own && VirtualProtect(&slots->u1.Function, sizeof(void*), PAGE_READWRITE, &old)) {
                InterlockedExchangePointer(reinterpret_cast<void**>(&slots->u1.Function), reinterpret_cast<void*>(own));
                VirtualProtect(&slots->u1.Function, sizeof(void*), old, &old);
                r.done = true;
            }
            out.push_back(std::move(r));
        }
    }
}

/// Before the first assembly loads: Wine's DLLs, and those under `kiln` (Kiln's and .NET's), get the system's functions
/// where a foreign DLL has none. mscoree.dll gets every one from the system: loading an assembly depends on it.
inline std::vector<RepairedImport> repair_system_imports(const std::vector<ForeignDll>& foreign, const std::wstring& kiln) {
    std::vector<RepairedImport> out;
    if (foreign.empty()) return out;
    const std::wstring system = system_folder(), own = kiln.empty() || kiln.back() == L'\\' ? kiln : kiln + L"\\";
    // Wine would load it with the first assembly and free it when that fails: it stays, with its slots repaired
    const HMODULE mscoree = LoadLibraryExW((system + L"mscoree.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    for (HMODULE m : loaded_modules()) {
        const std::wstring path = module_path(m);
        if (!under_folder(path, system) && !under_folder(path, own)) continue;
        for (const ForeignDll& f : foreign) repair_imports(m, path.substr(path.find_last_of(L'\\') + 1), f, m == mscoree, out);
    }
    return out;
}

/// The bytes of a loaded DLL's version resource, empty without one.
inline std::string version_resource(HMODULE m) {
    const HRSRC at = FindResourceW(m, MAKEINTRESOURCEW(VS_VERSION_INFO), MAKEINTRESOURCEW(16) /* RT_VERSION */);
    const HGLOBAL data = at ? LoadResource(m, at) : nullptr;
    const void* bytes = data ? LockResource(data) : nullptr;
    return bytes ? std::string(static_cast<const char*>(bytes), SizeofResource(m, at)) : std::string();
}

}  // namespace kiln::clr
