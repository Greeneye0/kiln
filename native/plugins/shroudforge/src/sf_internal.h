// SPDX-License-Identifier: MIT
// kiln-shroudforge: shared declarations (docs/kiln/shroudforge-compat.md).
#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <filesystem>
#include <string>

#include "joined_notice.h"
#include "kiln_api.h"

namespace ksf {

void logf(int32_t level, const char* fmt, ...);
std::string to_utf8(const std::wstring& w);
std::wstring to_wide(const std::string& s);

// ShroudForge's own settings file, <game>/shroudforge/config/modloader-config.json (read on each call, small file).
bool sf_module_enabled(const std::filesystem::path& root, const char* name);
std::filesystem::path sf_directory(const std::filesystem::path& root, const char* name, const char* fallback);

// ShroudForge's installed helper windows (client only), originally ported from windows-bootstrap/module_processes.cpp
// (MIT, bonsaibauer/shroudforge). Without the Modloader helper, retain its public Lua toggle event for Kiln.Ui.
// Never create/consume that event while the real helper owns it (or when self-hosted). `runtime_version`: the version
// of the runtime this start runs; `app_version`: the installed ShroudForge's, from <game>/shroudforge/version.json ("" when
// unreadable). An app older than the runtime opens no window; one of a version that cannot be read opens them as before,
// with one info line (helper_version.h).
void start_helper_processes(const std::filesystem::path& root, bool server, const std::string& runtime_version,
                            const std::string& app_version);
const char* helper_menu();  // helper | kiln | off | server | unavailable; also notices an exited helper
std::string helper_menu_key(const std::filesystem::path& root);
void stop_helper_processes();
// __COMPAT_LAYER=RunAsInvoker in this process while ShroudForge's runtime starts its own keyboard helper (around
// shroudforge_create, on the worker), then the old value back (processes.cpp says why that is harmless; elevation.h).
// Neither throws; the worker pairs them with a scope guard.
void invoker_environment_begin();
void invoker_environment_end();
// ShroudForge's own [sf] line said its keyboard helper needs administrator rights (error 740): one kiln.log line, once per
// process; the advice on what to untick unless a Kiln helper's error 740 gave it already.
void say_helper_needs_elevation(const std::filesystem::path& root);

// Engine hooks through kiln.hooks (host_hooks.cpp, kfc_host.h): the table kfc-runtime.dll accepts through
// KfcRuntimeSetHost, or null when kiln.hooks v2 is not available to this plugin.
struct KfcHost;
const KfcHost* host_table(const KilnApi* api, KilnOwner owner);
// The table's voxel writer (host_voxels.cpp): ShroudForge's runtime.world.voxel.write through kiln.build.
void host_voxels_attach(const KilnApi* api, KilnOwner owner, KfcHost* table);
// The worlds kiln-core reports now (any thread; all false when it cannot say). host_voxels.cpp.
joined::Worlds session_worlds(const KilnApi* api);
// A ShroudForge mod changes blocks in a game that joined a server (joined_notice.h): host_voxels.cpp calls `fn` (any thread)
// for each write it refuses there. plugin.cpp's fn tells it once per joined session, in kiln.log and through
// shroudforge.json "joinedWorldEdit" (Kiln.Ui's toast), naming the mod from ShroudForge's own line of it when one follows.
using JoinedRefusalFn = void (*)(const joined::Worlds& worlds);
void host_voxels_on_joined(JoinedRefusalFn fn);

// Where ShroudForge's mod shortcuts get their key state this start (key_feed.cpp): source "kiln" (Kiln's host key
// feed passes records), "waiting" (the feed has begun, kiln.ui comes at Kiln's plugin step; nothing is passed yet),
// "helper" (ShroudForge's own shroudforge.exe --keyboard-input or input already running) or "none", and why.
struct KeySource {
    const char* source;
    std::string reason;
};
// Client, a runtime with all seven host key feed exports (the fork's kiln/abi/input_host.h, version 1): calls begin, and
// with kiln.ui v5 there subscribes to the game window's input records first ("kiln"). `plugin_step_later`: the early
// on_ready, where kiln.ui is not published yet; without shroudforge.exe and with kiln.hooks served (this start has a
// plugin step) the feed begins alone ("waiting") and key_feed_attach subscribes. Call before shroudforge_create, on the
// thread of on_ready; `runtime` must stay loaded. Anything missing: no export is called and nothing changes.
KeySource key_feed_start(const KilnApi* api, KilnOwner owner, HMODULE runtime, const std::filesystem::path& game, bool server,
                         bool plugin_step_later);
// The plugin step's on_ready (boot thread; the worker may run): a waiting feed subscribes to kiln.ui v5 now. True with the
// final word in *out ("kiln" or "none"); false when there was nothing to attach or the teardown came first. A standby
// feed takes over here when shroudforge_create has returned and the helper is not running (true, "kiln").
bool key_feed_attach(const KilnApi* api, KilnOwner owner, KeySource* out);
// The worker, right after shroudforge_create returned a runtime: a standby feed (key_feed.cpp: "helper" at the early
// on_ready) whose plugin step has come asks begin now, and takes over when ShroudForge's own helper is not running. True
// with the final word ("kiln") in *out when it took over; false otherwise (the helper keeps the key state, or the plugin
// step has not come yet and asks itself in key_feed_attach).
bool key_feed_created(KeySource* out);
// A record export faulted and forwarding stopped for the session. Lock-free: the status writer can report it
// even if the boot thread is still publishing its attach result; no status allocation or file I/O on the window thread.
bool key_feed_faulted();
// Unsubscribes (waiting for a record in flight) and ends the feed; no feed export is called afterwards. Call before
// shroudforge_destroy. Does nothing without a feed. True with the final word in *out when the feed was still waiting
// for the plugin step's attach.
bool key_feed_stop(KeySource* out);

}  // namespace ksf
