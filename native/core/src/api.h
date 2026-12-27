// SPDX-License-Identifier: MIT
#pragma once
#include <string>
#include <vector>

#include "common.h"

namespace kiln {

const KilnApi* api();
namespace native_reload { struct ServiceReload; }
const native_reload::ServiceReload& native_service_reload();
void set_runtime_state(bool verified, bool hooks_enabled);
bool hooks_enabled();
void load_plugins();

// boot.json "plugins": every plugin DLL handled by load_plugins (services are not listed).
struct PluginRecord {
    std::string file, path, id, version;
    const char* status;  // loaded | failed | skipped
    std::string error;
};
const std::vector<PluginRecord>& plugin_records();
std::vector<std::string> published_services();  // "<name>@<version>" of services DLLs published at run time
// An owner the loader made for a kiln/services DLL of this very build (Kiln's own service, internal access granted).
// Any thread.
bool service_owner(KilnOwner owner);
// The matching build's kiln.world publisher, for cleanup before a server session starts. Zero if absent.
KilnOwner world_service_owner();
// An owner the loader made for a kiln/plugins DLL of this very build (Kiln's own shipped plugin).
// Does not grant kiln.internal.* tables (plugins keep the public KilnApi), but kiln.gate.functions treats
// it as a trusted Kiln component rather than an external advanced mod. Any thread.
bool trusted_plugin_owner(KilnOwner owner);
// A plugin's id and version for the log and the boot report, read under the fault guard: each shortened to its limit (id
// 256, version 128 bytes; *shortened then true), a null pointer read as no text. False when one cannot be read: the
// plugin is refused. load_plugins and the early plugins (early_plugins.cpp) alike. Any thread.
bool plugin_identity(const KilnPluginInfo& info, std::string* id, std::string* version, bool* shortened);

}  // namespace kiln
