// SPDX-License-Identifier: MIT
// SET-specific tools, independent of the managed UI's engine pages.
#pragma once
#include <filesystem>
#include <string>
#include "services/kiln_ui.h"

namespace setui {
struct Api {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* open)(KilnStr mod); // empty: all mods; any thread
};
const Api* service();
void configure(std::filesystem::path logs, std::filesystem::path control, void (*sink)(const char*) = nullptr);
// This start runs no SET mod: its crash is not blamed on SET next time, and the last SET session's crash notice does not open
// (after configure, it takes back what configure read and marked).
void sessionOff(std::filesystem::path control);
void bind(const KilnUiApi* ui, KilnOwner owner);  // the tools' key; nothing in the game's menus yet (modsInstalled)
// A SET mod is installed (at start, or found by a later load: reload()): "SET tools" goes in the game's main and pause
// menus, once, and the session is SET's (sessionOff undone). Any thread; nothing before bind or after stop.
void modsInstalled();
// A later load found no SET mod (every one was removed while the game ran): "SET tools" leaves the game's menus again. Any
// thread; nothing before bind, after stop, or while the entry is not there.
void modsGone();
void draw();                         // render thread; never enters Lua or reads entity memory
void stop();                        // no further tools or captured input
bool isOpen();                       // a SET window is shown (the crash notice too)
bool hasInput();                     // SET tools have the game's input: the runtime's "overlay open"
void line(const char* text);         // bounded console history, any thread
std::string logText(bool previous); // redacted payload; no clipboard/file writes
}
