// SPDX-License-Identifier: MIT
// Another tool's DLL beside the game under a system DLL's name, for test-clr-foreign-dll-wine.sh:
//   FOREIGN_ONE    dbghelp.dll with the one function the game imports
//   FOREIGN_HOOK   the same, and it sends one of the game's functions to its own code
//   FOREIGN_WHOLE  FOREIGN_HOOK with the functions Wine's mscoree.dll wants too
//   FOREIGN_OTHER  a DLL with one function nobody asks for (as version.dll, winmm.dll, shlwapi.dll ...)
#include <windows.h>

#include <cstring>

#if defined(FOREIGN_OTHER)
extern "C" __declspec(dllexport) int kiln_test_foreign() { return 1; }
#else
extern "C" __declspec(dllexport) BOOL WINAPI MiniDumpWriteDump(HANDLE, DWORD, HANDLE, int, void*, void*, void*) {
    SetLastError(0x4B494C4E);  // host.cpp: this DLL answered
    return FALSE;
}
#endif

#if defined(FOREIGN_FORWARD)
#pragma comment(linker, "/export:ImageNtHeader=ntdll.RtlImageNtHeader")
#endif
#if defined(FOREIGN_WHOLE) || defined(FOREIGN_PARTIAL)
extern "C" __declspec(dllexport) unsigned image_calls = 0;
extern "C" __declspec(dllexport) void* WINAPI ImageNtHeader(void* base) {
    ++image_calls;
    return static_cast<char*>(base) + reinterpret_cast<IMAGE_DOS_HEADER*>(base)->e_lfanew;
}
#endif
#if defined(FOREIGN_WHOLE)
extern "C" __declspec(dllexport) void* WINAPI ImageRvaToVa(IMAGE_NT_HEADERS* nt, void* base, ULONG rva, IMAGE_SECTION_HEADER**) {
    auto* s = IMAGE_FIRST_SECTION(nt);
    for (int i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++s)
        if (rva >= s->VirtualAddress && rva < s->VirtualAddress + s->SizeOfRawData)
            return static_cast<char*>(base) + s->PointerToRawData + (rva - s->VirtualAddress);
    return nullptr;
}
#endif

#if defined(FOREIGN_HOOK) || defined(FOREIGN_WHOLE)
static int replacement() { return 2; }
static void hook_game() {
    auto* at = reinterpret_cast<unsigned char*>(GetProcAddress(GetModuleHandleW(nullptr), "game_function"));
    DWORD old = 0;
    if (!at || !VirtualProtect(at, 12, PAGE_EXECUTE_READWRITE, &old)) return;
    unsigned char jump[12] = {0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xE0};  // mov rax, replacement; jmp rax
    void* to = reinterpret_cast<void*>(&replacement);
    std::memcpy(jump + 2, &to, 8);
    std::memcpy(at, jump, 12);
    VirtualProtect(at, 12, old, &old);
    FlushInstructionCache(GetCurrentProcess(), at, 12);
}
BOOL WINAPI DllMain(HINSTANCE, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) hook_game();
    return TRUE;
}
#endif
