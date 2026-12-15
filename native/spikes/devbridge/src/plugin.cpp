// SPDX-License-Identifier: MIT
// kiln-devbridge: a developer tool that lets a script talk to a running game over a named pipe (docs/kiln/devbridge.md).
// EMF's debug bridge protocol 1 (one JSON object per line), served from a plugin that mostly uses what Kiln already offers:
//   hello, state, wait, log, mods, console, screenshot, load_world, quit.
// Only load_world and state.character touch the game itself (game_menu.h: three hooks on the main menu's functions, reads of
// its objects, four posted menu commands), and only when the bridge is on and Kiln qualifies this game build for it.
// Everything else comes from the any-thread calls of KilnApi (session) and of kiln.client, kiln.players and kiln.time; the log
// is kiln/logs/kiln.log followed by this plugin's worker; mods are Kiln's own state files; console lines go through the
// console drop folder (kiln/control/console/<name>.cmd -> <name>.result.json); screenshots are kiln.render's read-back of a
// render texture (client only), written as PNG files under
// kiln/state/devbridge-screens by the plugin's own thread (the game's threads never wait for it).
// Never shipped: built only on request into bin/tests/devbridge/ (native/spikes/devbridge/CMakeLists.txt). Off unless
// kiln.json has "developer_debugging": true AND kiln/control/devbridge.on exists; off, it starts nothing and writes nothing.
// It fails closed: a Kiln folder it cannot name (no path, or a relative one) keeps it off, never a path relative to the
// current directory; the marker must be a plain file; files it reads or writes must not be links (reparse points) or
// folders, checked on the opened handle; with no integrity level to label the pipe with, it stays off (pipe_server.cpp).
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <array>
#include <cstring>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "console_file.h"
#include "folder_path.h"
#include "game_menu.h"
#include "bars.h"
#include "hud.h"
#include "json_out.h"
#include "kiln_api.h"
#include "log_ring.h"
#include "log_tail.h"
#include "pipe_server.h"
#include "png.h"
#include "protocol.h"
#include "service.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_players.h"
#include "services/kiln_render.h"
#include "services/kiln_time.h"
#include "services/kiln_ui_gamehud.h"
#include "services/kiln_ui_playerbars.h"
#include "services/kiln_ui.h"
#include "shot.h"
#include "state.h"
#include "switch.h"

using namespace kiln::devbridge;

namespace {

constexpr char kId[] = "devbridge";
constexpr char kVersion[] = "0.1.0";
constexpr char kBridgeVersion[] = "kiln-devbridge 0.1.0";
constexpr const char* kCapName = "devbridge.bridge";
constexpr uint32_t kWorkerMs = 100;           // the worker's pace: log reads and console results
constexpr size_t kResultFileMax = 1u << 20;   // a console result file bigger than this is not read
constexpr uint64_t kOrphanMs = 10 * 60 * 1000;  // a result file of a command that timed out is looked for this long

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
uint32_t g_side = KILN_SIDE_CLIENT;
SwitchState g_switch;
GameMenu g_game_menu;  // load_world and state.character: set once before the pipe starts, empty unless Kiln qualifies this build
std::string g_path_problem;  // set when Kiln named no folder the switch needs: the plugin stays off and says why
const KilnCapsApi* g_caps = nullptr;
const KilnClientApi* g_client = nullptr;
const KilnPlayersApi* g_players = nullptr;
const KilnTimeApi* g_time = nullptr;
const KilnRenderApi* g_render = nullptr;
const KilnUiApi* g_ui = nullptr;

void say(int level, const std::string& text) {
    if (g_api) g_api->log(g_owner, level, KilnStr{text.data(), text.size()});
}

void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps) g_caps->report(g_owner, KilnStr{kCapName, std::strlen(kCapName)}, state, reason, KilnStr{text.data(), text.size()});
}

std::wstring to_wide(const std::string& s) {
    if (s.empty()) return L"";
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n > 0 ? n : 0), L'\0');
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

std::string to_utf8(const std::wstring& w) {
    if (w.empty()) return "";
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n > 0 ? n : 0), '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

// A Kiln folder (KILN_PATH_*) as an absolute wide path with a trailing backslash; "" when Kiln has none.
std::wstring folder(int32_t kind) {
    size_t need = 0;
    char buf[1024];
    KilnResult r = g_api->path(kind, buf, sizeof buf, &need);
    if (r == KILN_OK) return folder_from(to_wide(std::string(buf, need > sizeof buf ? sizeof buf : need)));
    if (r != KILN_ERR_BUFFER_TOO_SMALL || need == 0 || need > 32768) return L"";
    std::string big(need, '\0');
    if (g_api->path(kind, big.data(), big.size(), &need) != KILN_OK || need > big.size()) return L"";
    return folder_from(to_wide(big.substr(0, need)));
}

// `name` in the Kiln folder `kind`; "" ("no path") when Kiln has no such folder. Every path of this plugin is built here.
std::wstring kiln_path(int32_t kind, const wchar_t* name) { return join_folder(folder(kind), name); }

// Opens `path` without following a link (FILE_FLAG_OPEN_REPARSE_POINT; a symlink, junction or other reparse point opens as
// itself) and accepts the handle only when what it is open on is a plain file: not a folder, not a reparse point. The check
// is on the handle, so nothing can swap the file between the check and the use. Returns INVALID_HANDLE_VALUE otherwise;
// *refused tells a link or folder (true) from any other failure.
HANDLE open_plain(const std::wstring& path, DWORD access, DWORD share, DWORD disposition, bool* refused = nullptr) {
    if (refused) *refused = false;
    if (path.empty()) return INVALID_HANDLE_VALUE;
    HANDLE h = CreateFileW(path.c_str(), access, share, nullptr, disposition, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
                           nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        if (refused && GetLastError() == ERROR_ACCESS_DENIED) {  // a folder cannot be opened this way: not a plain file either
            const DWORD a = GetFileAttributesW(path.c_str());
            *refused = a != INVALID_FILE_ATTRIBUTES && (a & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT));
        }
        return INVALID_HANDLE_VALUE;
    }
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(h, &info) || (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) {
        if (refused) *refused = true;
        CloseHandle(h);
        SetLastError(ERROR_CANT_ACCESS_FILE);
        return INVALID_HANDLE_VALUE;
    }
    return h;
}

// Something other than a plain file is at `path` (a folder, a link of any kind, a dangling one).
bool is_link_or_folder(const std::wstring& path) {
    const DWORD a = GetFileAttributesW(path.c_str());
    if (a != INVALID_FILE_ATTRIBUTES) return (a & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0;
    const DWORD e = GetLastError();  // a dangling link: the attributes of its target are not there
    if (e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND) {
        WIN32_FIND_DATAW fd;
        HANDLE f = FindFirstFileW(path.c_str(), &fd);  // finds the entry itself, link or not
        if (f == INVALID_HANDLE_VALUE) return false;
        FindClose(f);
        return true;
    }
    return e != ERROR_INVALID_NAME;
}

// The marker: `path` is a plain file (not a folder, a symlink, a junction or a dangling link).
bool is_plain_file(const std::wstring& path) {
    HANDLE h = open_plain(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, OPEN_EXISTING);
    if (h == INVALID_HANDLE_VALUE) return false;
    CloseHandle(h);
    return true;
}

bool exists(const std::wstring& path) { return !path.empty() && GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES; }

// A folder this plugin writes into or deletes in: it is not there yet (made later) or it is a plain folder, not a link.
bool folder_is_plain(const std::wstring& dir_with_backslash) {
    if (dir_with_backslash.empty()) return false;
    std::wstring d = dir_with_backslash;
    while (d.size() > 3 && d.back() == L'\\') d.pop_back();
    const DWORD a = GetFileAttributesW(d.c_str());
    if (a == INVALID_FILE_ATTRIBUTES) {
        const DWORD e = GetLastError();
        return (e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND) && !is_link_or_folder(d);
    }
    return (a & FILE_ATTRIBUTE_DIRECTORY) && !(a & FILE_ATTRIBUTE_REPARSE_POINT);
}

// The file's text, at most `cap` bytes. 1: read, 0: no such file, -1: unreadable, too big, or a link or folder.
int read_text_file(const std::wstring& path, size_t cap, std::string* out) {
    HANDLE h = open_plain(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, OPEN_EXISTING);
    if (h == INVALID_HANDLE_VALUE) {
        const DWORD e = GetLastError();
        return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND ? 0 : -1;
    }
    LARGE_INTEGER size{};
    int result = -1;
    if (GetFileSizeEx(h, &size) && size.QuadPart >= 0 && static_cast<uint64_t>(size.QuadPart) <= cap) {
        out->assign(static_cast<size_t>(size.QuadPart), '\0');
        DWORD n = 0;
        if (out->empty() || (ReadFile(h, out->data(), static_cast<DWORD>(out->size()), &n, nullptr) && n == out->size()))
            result = 1;
    }
    CloseHandle(h);
    return result;
}

// Writes `size` bytes at `data` to `path` through a temporary file and a rename, so a reader never sees half of it. Refuses a
// path where the file, its .tmp or the folder is a link or a folder: the .tmp is created new (a leftover plain file of a crash
// is removed first, anything else is left alone and refused), and a link or folder at the target is not replaced. With
// `replace` false an existing target (of any kind) makes it fail and stay as it was.
bool write_file_atomic(const std::wstring& path, const void* data, size_t size, bool replace) {
    if (path.empty()) return false;
    const std::wstring tmp = path + L".tmp";
    HANDLE h = open_plain(tmp, GENERIC_WRITE, 0, CREATE_NEW);
    if (h == INVALID_HANDLE_VALUE && GetLastError() == ERROR_FILE_EXISTS) {
        if (is_link_or_folder(tmp)) return false;
        DeleteFileW(tmp.c_str());
        h = open_plain(tmp, GENERIC_WRITE, 0, CREATE_NEW);
    }
    if (h == INVALID_HANDLE_VALUE) return false;
    bool wrote = true;
    for (size_t at = 0; wrote && at < size;) {  // WriteFile takes a DWORD: a big picture goes in pieces
        const DWORD want = static_cast<DWORD>(size - at < (1u << 28) ? size - at : (1u << 28));
        DWORD n = 0;
        wrote = WriteFile(h, static_cast<const char*>(data) + at, want, &n, nullptr) && n == want;
        at += n;
    }
    CloseHandle(h);
    if (wrote && !(replace && is_link_or_folder(path)) &&
        MoveFileExW(tmp.c_str(), path.c_str(), replace ? MOVEFILE_REPLACE_EXISTING : 0))
        return true;
    DeleteFileW(tmp.c_str());
    return false;
}
bool write_file_atomic(const std::wstring& path, const std::string& bytes, bool replace) {
    return write_file_atomic(path, bytes.data(), bytes.size(), replace);
}

// ---- what the game says (Kiln's any-thread calls only) ----

bool world_running() {
    KilnSessionInfo si{};
    si.size = sizeof si;
    return g_api->session(&si) == KILN_OK && si.state != KILN_SESSION_NONE;
}

uint32_t local_player() {
    KilnClientState cs{};
    cs.size = sizeof cs;
    if (!g_client || g_client->state(&cs) != KILN_OK || !(cs.flags & KILN_CLIENT_LOCAL_PLAYER)) return 0;
    return cs.local_player;
}

bool player_exists() {
    if (!world_running()) return false;
    if (g_side == KILN_SIDE_CLIENT) return local_player() != 0;
    KilnPlayersStatus st{};
    st.size = sizeof st;
    return g_players && g_players->status(&st) == KILN_OK && st.in_game > 0;
}

StateSnapshot read_state() {
    StateSnapshot s;
    s.side = g_side == KILN_SIDE_CLIENT ? "client" : "server";
    if (g_game_menu.character) s.character = g_game_menu.character();
    KilnSessionInfo si{};
    si.size = sizeof si;
    if (g_api->session(&si) != KILN_OK) {
        s.world_status = "unknown";  // a world tick faulted: Kiln cannot tell any more
        return s;
    }
    s.generation = si.generation;
    if (si.state == KILN_SESSION_DEDICATED) s.world_kind = "dedicated";
    if (si.state == KILN_SESSION_HOST) s.world_kind = "server";
    if (si.state == KILN_SESSION_REMOTE) s.world_kind = "client";
    if (si.state == KILN_SESSION_NONE) return s;
    s.world_status = "running";
    if (si.worlds[KILN_WORLD_SERVER]) s.server_steps = si.steps[KILN_WORLD_SERVER];
    if (si.worlds[KILN_WORLD_CLIENT]) s.client_steps = si.steps[KILN_WORLD_CLIENT];
    if (g_side == KILN_SIDE_CLIENT) {
        if (const uint32_t id = local_player()) {
            s.player_id = id;
            KilnVec3 v{};
            if (g_players && g_players->position(id, &v) == KILN_OK) s.position = std::array<double, 3>{v.x, v.y, v.z};
        }
    }
    if (g_side == KILN_SIDE_CLIENT && g_time && g_time->header.size >= offsetof(KilnTimeApi, client_get) + sizeof(void*)) {
        KilnTimeClientState ts{};
        ts.size = sizeof ts;
        if (g_time->client_get(&ts) == KILN_OK) s.time_of_day_h = ts.hours;
    } else if (g_time) {
        KilnTimeState ts{};
        ts.size = sizeof ts;
        if (g_time->get(&ts) == KILN_OK) s.time_of_day_h = ts.hours;
    }
    return s;
}

// mods.json and emf.json under the state folder, as one list; a missing, half-written or oversized file adds nothing and
// is named in "sources".
std::string read_mods_members() {
    std::vector<ModRecord> mods;
    JsonObj sources;
    const struct {
        const wchar_t* file;
        const char* name;
        const char* engine;
    } files[] = {{L"mods.json", "mods.json", "kiln"}, {L"emf.json", "emf.json", "emf"}};
    for (const auto& f : files) {
        std::string text;
        const std::wstring file = kiln_path(KILN_PATH_STATE, f.file);  // no state folder: no path: nothing read
        const int got = file.empty() ? 0 : read_text_file(file, kModsFileMax, &text);
        if (got == 0) {
            sources.str(f.name, "missing");
        } else if (got < 0) {
            sources.str(f.name, "unreadable or over 4 MiB");
        } else {
            std::string why = parse_mods(text, f.engine, &mods);
            sources.str(f.name, why);
        }
    }
    return "\"mods\":" + mods_json(mods) + ",\"sources\":" + sources.text();
}

// ---- the log: kiln/logs/kiln.log into the ring ----

LogRing g_ring(5000);
LogTail g_tail(g_ring);

// One look at the file: true when it read a full chunk (there may be more to read at once).
bool tail_log_once(const std::wstring& path) {
    // a link or a folder in place of kiln.log is not read (checked on the opened handle), the same as no file
    bool refused = false;
    HANDLE h = open_plain(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, OPEN_EXISTING, &refused);
    if (h == INVALID_HANDLE_VALUE) {
        static bool said = false;
        if (refused && !said) {
            said = true;
            say(KILN_LOG_WARN, "dev bridge: kiln/logs/kiln.log is a link or a folder: the log is not read");
        }
        g_tail.plan(false, 0, 0);
        return false;
    }
    BY_HANDLE_FILE_INFORMATION info{};
    LARGE_INTEGER size{};
    bool more = false;
    if (GetFileInformationByHandle(h, &info) && GetFileSizeEx(h, &size)) {
        const uint64_t created = (static_cast<uint64_t>(info.ftCreationTime.dwHighDateTime) << 32) | info.ftCreationTime.dwLowDateTime;
        const uint64_t index = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
        const LogTail::Plan p = g_tail.plan(true, created ^ (index * 0x9E3779B97F4A7C15ull), static_cast<uint64_t>(size.QuadPart));
        std::string buf(static_cast<size_t>(p.bytes), '\0');
        LARGE_INTEGER at{};
        at.QuadPart = static_cast<LONGLONG>(p.offset);
        DWORD n = 0;
        if (p.bytes && SetFilePointerEx(h, at, nullptr, FILE_BEGIN) &&
            ReadFile(h, buf.data(), static_cast<DWORD>(buf.size()), &n, nullptr) && n) {
            g_tail.feed(buf.data(), n);
            more = p.bytes == LogTail::kChunk;
        }
    }
    CloseHandle(h);
    return more;
}

// ---- console: the drop folder ----

class ConsoleRunner {
public:
    // "" (no console folder, or it is a link): the console is off, and nothing here touches any folder.
    void set_dir(std::wstring dir) { dir_ = std::move(dir); }
    const std::wstring& dir() const { return dir_; }

    // Removes what an earlier run left: a .cmd would run at the next world step, a result nobody asked for is clutter.
    // Folders and links named like a stale file are left alone (a link's target is never touched).
    void sweep_stale() const {
        if (dir_.empty()) return;
        for (const wchar_t* pattern : {L"devbridge-*.cmd", L"devbridge-*.result.json", L"devbridge-*.tmp"}) {
            WIN32_FIND_DATAW fd;
            HANDLE h = FindFirstFileW((dir_ + pattern).c_str(), &fd);
            if (h == INVALID_HANDLE_VALUE) continue;
            do {
                if (fd.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
                DeleteFileW((dir_ + fd.cFileName).c_str());
            } while (FindNextFileW(h, &fd));
            FindClose(h);
        }
    }

    // Pipe thread: writes the line's file, or answers at once. `done` runs once, on this thread or the worker's.
    void submit(const std::string& text, uint32_t timeout_ms, std::function<void(ConsoleResult)> done) {
        if (dir_.empty()) {
            ConsoleResult r;
            r.status = "timeout";
            r.error = "the console folder is not available (Kiln has no control folder, or it is a link)";
            return done(std::move(r));
        }
        if (!world_running()) {  // the folder is read only while a world steps: a file written now would run at the next one
            ConsoleResult r;
            r.status = "needs_world";
            r.error = "no world is running: the console folder is read only while a world steps";
            return done(std::move(r));
        }
        Job j;
        j.number = ++counter_;
        j.stem = console_file::stem(GetCurrentProcessId(), j.number);
        j.cmd = dir_ + to_wide(j.stem) + L".cmd";
        j.result = dir_ + to_wide(j.stem) + L".result.json";
        j.deadline = GetTickCount64() + timeout_ms;
        j.done = std::move(done);
        CreateDirectoryW(dir_.c_str(), nullptr);  // Kiln makes it when it first polls; before that there is nothing to read
        if (!write_file_atomic(j.cmd, console_file::cmd_bytes(text), false)) {
            ConsoleResult r;
            r.status = "timeout";
            r.error = "the command file could not be written to " + to_utf8(dir_);
            return j.done(std::move(r));
        }
        const std::lock_guard<std::mutex> l(m_);
        jobs_.push_back(std::move(j));
    }

    // Worker: looks for results, ends jobs that ran out of time, tidies results nobody waits for any more.
    void poll() {
        std::vector<std::pair<Job, ConsoleResult>> answers;
        const uint64_t now = GetTickCount64();
        {
            const std::lock_guard<std::mutex> l(m_);
            for (auto it = jobs_.begin(); it != jobs_.end();) {
                ConsoleResult r;
                bool done = false;
                std::string text;
                if (read_text_file(it->result, kResultFileMax, &text) == 1) {
                    console_file::Outcome o;
                    std::string why;
                    if (console_file::parse_result(text, to_utf8(it->stem_file()), &o, &why)) {
                        r.status = o.status;
                        r.ok = o.ok;
                        r.running = o.running;
                        r.error = o.error;
                        r.lines = std::move(o.output);
                        r.truncated = o.truncated;
                        DeleteFileW(it->result.c_str());
                        done = true;
                    } else {
                        it->last_why = why;
                    }
                }
                if (!done && now >= it->deadline) {
                    if (DeleteFileW(it->cmd.c_str())) {  // never taken: no world step read the folder
                        r.status = "needs_world";
                        r.error = "the console folder was not read in time: no world is stepping (a menu that pauses the game stops it)";
                    } else {  // taken, but no answer yet: it may still come, and is deleted when it does
                        r.status = "timeout";
                        r.error = "the world took the line but did not answer in time" +
                                  (it->last_why.empty() ? std::string() : " (" + it->last_why + ")");
                        orphans_.push_back({it->result, now + kOrphanMs});
                    }
                    done = true;
                }
                if (done) {
                    answers.emplace_back(std::move(*it), std::move(r));
                    it = jobs_.erase(it);
                } else {
                    ++it;
                }
            }
            for (auto it = orphans_.begin(); it != orphans_.end();) {  // a late result of a line that timed out
                const bool came = exists(it->path);
                if (came) DeleteFileW(it->path.c_str());
                it = (came && !exists(it->path)) || now >= it->until ? orphans_.erase(it) : std::next(it);
            }
        }
        for (auto& [job, r] : answers) job.done(std::move(r));
    }

    // Unload: lines still waiting are taken back.
    void cancel_all() {
        std::vector<Job> jobs;
        {
            const std::lock_guard<std::mutex> l(m_);
            jobs.swap(jobs_);
        }
        for (auto& j : jobs) {
            DeleteFileW(j.cmd.c_str());
            ConsoleResult r;
            r.status = "timeout";
            r.error = "the bridge is stopping";
            j.done(std::move(r));
        }
    }

private:
    struct Job {
        uint64_t number = 0;
        std::string stem;
        std::wstring cmd, result;
        uint64_t deadline = 0;
        std::string last_why;
        std::function<void(ConsoleResult)> done;
        std::wstring stem_file() const { return to_wide(stem) + L".cmd"; }
    };
    struct Orphan {
        std::wstring path;
        uint64_t until;
    };
    std::wstring dir_;
    std::atomic<uint64_t> counter_{0};
    std::mutex m_;
    std::vector<Job> jobs_;
    std::vector<Orphan> orphans_;
};

// ---- screenshot: kiln.render's read-back ----
//
// The call sequence, all on the shot thread (kiln.render's texture functions: "any thread", kiln_render.h "Threads: every
// texture function on any thread"; kiln.ui's status: "any thread", kiln_ui.h; KilnApi::session: "Any thread"), never on a
// game thread and never on the pipe thread:
//   ui.status -> the game's picture size (swapchain extent) and colour space
//   render.texture_status -> available? (0: its detail says why)
//   render.texture_create(owner, w, h) -> a texture (w, h = the picture, at most 4096 a side)
//   render.texture_capture(texture, READBACK, whole picture) -> queued for Kiln's next overlay frame
//   render.texture_info(texture) every 10 ms until flags has PIXELS (or the texture ends or fails, or 5 s pass)
//   render.texture_read(texture, buffer, w * h * 4) -> 8-bit sRGB RGBA, rows top down
//   render.texture_release(texture) -> always, on every path
// then box filter (max_width), PNG, and the file, with no kiln.render call and no game thread involved.

// kiln.render's words for a texture's reason (KilnRenderTextureInfo.reason, and a capture's refusal).
std::string render_reason_words(uint32_t reason) {
    switch (reason) {
        case KILN_RENDER_TEXTURE_OK: return "no reason given";
        case KILN_RENDER_TEXTURE_NO_BACKEND: return "this process has no render textures (a dedicated server, or no Kiln overlay)";
        case KILN_RENDER_TEXTURE_OVERLAY_OFF: return "Kiln's overlay does not draw with Vulkan in this session";
        case KILN_RENDER_TEXTURE_UNREADABLE: return "the game's swapchain cannot be copied from (the surface offers no TRANSFER_SRC usage)";
        case KILN_RENDER_TEXTURE_FORMAT: return "the game's picture format cannot be blitted on this GPU";
        case KILN_RENDER_TEXTURE_RELEASED: return "the texture was released";
        case KILN_RENDER_TEXTURE_OWNER: return "the plugin was unloaded";
        case KILN_RENDER_TEXTURE_WORLD: return "the client world stopped or another started during the capture";
        case KILN_RENDER_TEXTURE_DEVICE: return "the game's graphics device went away or changed";
        case KILN_RENDER_TEXTURE_GPU_MEMORY: return "the GPU image or its read-back buffer could not be made";
        case KILN_RENDER_TEXTURE_OWNER_LIMIT: return "this plugin already holds 16 render textures";
        case KILN_RENDER_TEXTURE_TOTAL_LIMIT: return "64 render textures exist";
        case KILN_RENDER_TEXTURE_MEMORY_LIMIT: return "the render textures' memory budget is used up";
        case KILN_RENDER_TEXTURE_PICTURE_CHANGED: return "the game's picture format changed since the capture";
        case KILN_RENDER_TEXTURE_IMAGE_LIMIT: return "kiln.ui's 960 overlay images exist";
        default: return "an unknown reason";
    }
}

std::string render_why(const char* what, uint32_t reason, const KilnRenderTextureInfo& info) {
    std::string s = std::string(what) + ": " + render_reason_words(reason) + " (kiln.render reason " + std::to_string(reason);
    const size_t n = strnlen(info.detail, sizeof info.detail);
    if (n) s += ": " + std::string(info.detail, n);
    return s + ")";
}

// The hdr flag: the game's swapchain is HDR10 (PQ) or scRGB (VK_COLOR_SPACE_HDR10_ST2084_EXT, _EXTENDED_SRGB_LINEAR_EXT), the
// two kiln.render maps to 8-bit sRGB.
bool hdr_color_space(uint32_t color_space) { return color_space == 1000104008u || color_space == 1000104002u; }

// The folder for the pictures, made when it is not there, and held open: a folder open without FILE_SHARE_DELETE cannot be
// renamed or replaced by a link while the plugin writes into it. INVALID_HANDLE_VALUE (and *why) when Kiln has no state
// folder, or anything but a plain folder is in the way (*refused: a link or a non-folder).
HANDLE open_screens_folder(std::wstring* dir_out, std::string* why, bool* refused) {
    *refused = false;
    const std::wstring state = folder(KILN_PATH_STATE);
    if (state.empty()) {
        *why = "Kiln did not name its state folder";
        return INVALID_HANDLE_VALUE;
    }
    if (!folder_is_plain(state)) {
        *refused = true;
        *why = "kiln/state is a link or not a folder";
        return INVALID_HANDLE_VALUE;
    }
    const std::wstring dir = join_folder(state, L"devbridge-screens\\");
    *dir_out = dir;
    if (!folder_is_plain(dir)) {
        *refused = true;
        *why = "kiln/state/devbridge-screens is a link or not a folder: no picture is written";
        return INVALID_HANDLE_VALUE;
    }
    CreateDirectoryW(dir.c_str(), nullptr);  // already there is fine; the open below tells what is there now
    std::wstring bare = dir;
    while (bare.size() > 3 && bare.back() == L'\\') bare.pop_back();
    HANDLE h = CreateFileW(bare.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
                           FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    BY_HANDLE_FILE_INFORMATION info{};
    if (h == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(h, &info) || !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
        const DWORD e = GetLastError();
        if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
        *refused = h != INVALID_HANDLE_VALUE;  // opened, but not a plain folder
        *why = *refused ? "kiln/state/devbridge-screens is a link or not a folder: no picture is written"
                        : "kiln/state/devbridge-screens could not be made or opened (error " + std::to_string(e) + ")";
        return INVALID_HANDLE_VALUE;
    }
    return h;
}

// Keeps the newest kShotKeep pictures of the ones this plugin wrote (names in exactly shot-<date>-<time>-<n>.png form, plain
// files only: a folder or a link named like one is not counted and not touched), and takes away leftover .tmp files of them.
void prune_screens(const std::wstring& dir) {
    std::vector<std::string> names;
    std::vector<std::string> tmps;
    for (const wchar_t* pattern : {L"shot-*.png", L"shot-*.png.tmp"}) {
        WIN32_FIND_DATAW fd;
        HANDLE h = FindFirstFileW((dir + pattern).c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) continue;
        do {
            if (fd.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
            std::string n;
            bool ascii = true;
            for (const wchar_t* c = fd.cFileName; *c; ++c) {
                ascii = ascii && *c < 0x80;
                n += static_cast<char>(*c);
            }
            if (!ascii) continue;
            if (n.size() > 4 && n.compare(n.size() - 4, 4, ".tmp") == 0) {
                if (parse_shot_name(n.substr(0, n.size() - 4))) tmps.push_back(n);
            } else {
                names.push_back(n);
            }
        } while (FindNextFileW(h, &fd));
        FindClose(h);
    }
    for (const auto& n : retention_victims(names, kShotKeep)) DeleteFileW((dir + to_wide(n)).c_str());
    for (const auto& n : tmps) DeleteFileW((dir + to_wide(n)).c_str());
}

class ShotRunner {
public:
    // Pipe thread: starts the shot on a thread of its own, or says why not. `done` runs once, from that thread.
    Refusal start(const ShotOptions& opt, std::function<void(const ShotResult&)> done) {
        if (!gate_.try_begin()) return Refusal{code::kBusy, "another screenshot is still being taken: wait for it"};
        const std::lock_guard<std::mutex> l(m_);
        if (stopping_) {  // unload has begun: no new thread may start after stop() has joined the last one
            gate_.end();
            return Refusal{code::kUnavailable, "the bridge is stopping"};
        }
        if (thread_.joinable()) thread_.join();  // the last one has answered (it let go of the gate first)
        cancel_ = false;
        try {
            thread_ = std::thread([this, opt, done = std::move(done)] {
                ShotResult r = take(opt);
                gate_.end();  // before the answer: a client that asks again at once is not told "busy"
                done(r);
            });
        } catch (...) {
            gate_.end();
            return Refusal{code::kUnavailable, "the screenshot thread could not be started"};
        }
        return {};
    }

    // Unload: a shot that runs is told to stop and joined (its loops look at the flag every 10 ms).
    // From now on start() refuses.
    void stop() {
        cancel_ = true;
        const std::lock_guard<std::mutex> l(m_);
        stopping_ = true;
        if (thread_.joinable()) thread_.join();
    }

private:
    ShotGate gate_;
    std::mutex m_;
    std::thread thread_;
    bool stopping_ = false;  // guarded by m_
    std::atomic<bool> cancel_{false};
    std::atomic<uint32_t> counter_{0};

    static ShotResult fail(const char* code, std::string error) {
        ShotResult r;
        r.code = code;
        r.error = std::move(error);
        say(KILN_LOG_WARN, "dev bridge: screenshot failed: " + r.error);
        return r;
    }

    // The texture, ended however the shot ends.
    struct Texture {
        KilnHandle h = 0;
        Texture() = default;
        Texture(const Texture&) = delete;
        Texture& operator=(const Texture&) = delete;
        void release() {
            if (h) g_render->texture_release(h);
            h = 0;
        }
        ~Texture() { release(); }
    };

    bool session_generation(uint32_t* gen) const {
        KilnSessionInfo si{};
        si.size = sizeof si;
        if (g_api->session(&si) != KILN_OK) return false;
        *gen = si.generation;
        return true;
    }

    ShotResult take(const ShotOptions& opt) {
        const uint64_t t0 = GetTickCount64();
        // the picture: its size and colour space
        KilnUiStatus ui{};
        ui.size = sizeof ui;
        if (g_ui->status(&ui) != KILN_OK) return fail(code::kUnavailable, "kiln.ui could not say how big the game's picture is");
        if (!ui.swapchain || ui.width == 0 || ui.height == 0) {
            const size_t n = strnlen(ui.error, sizeof ui.error);
            return fail(code::kUnavailable, "the game has no picture to take yet (no swapchain" +
                                                (n ? ": " + std::string(ui.error, n) : std::string()) + ")");
        }
        const PictureSize tex = texture_size_for(ui.width, ui.height);
        if (tex.empty() || tex.w > kRenderMaxSide || tex.h > kRenderMaxSide)
            return fail(code::kUnavailable, "the game's picture has no usable size");
        const bool hdr = hdr_color_space(ui.color_space);
        uint32_t gen0 = 0;
        if (!session_generation(&gen0)) return fail(code::kUnavailable, "Kiln cannot tell the world's state (a world tick faulted)");

        KilnRenderTextureStatus st{};
        st.size = sizeof st;
        if (g_render->texture_status(&st) != KILN_OK) return fail(code::kUnavailable, "kiln.render could not say whether render textures work");
        if (!st.available) {
            const size_t n = strnlen(st.detail, sizeof st.detail);
            return fail(code::kUnavailable, "render textures do not work now" + (n ? ": " + std::string(st.detail, n) : std::string()));
        }

        Texture t;
        KilnRenderTextureInfo info{};
        info.size = sizeof info;
        const KilnResult created = g_render->texture_create(g_owner, tex.w, tex.h, &t.h);
        if (created != KILN_OK || !t.h) {
            t.h = 0;
            return fail(code::kUnavailable, "kiln.render did not make a texture of " + std::to_string(tex.w) + "x" + std::to_string(tex.h) +
                                                " (error " + std::to_string(created) + ")");
        }
        if (g_render->texture_info(t.h, &info) != KILN_OK) return fail(code::kUnavailable, "kiln.render does not know the texture it just made");
        if (info.state == KILN_RENDER_TEXTURE_FAILED || info.state == KILN_RENDER_TEXTURE_UNAVAILABLE || info.state == KILN_RENDER_TEXTURE_ENDED)
            return fail(code::kUnavailable, render_why("kiln.render has no texture for us", info.reason, info));

        KilnRenderCapture req{};
        req.size = sizeof req;
        req.flags = KILN_RENDER_CAPTURE_READBACK;  // x0..y1 all 0: the whole picture
        const KilnResult asked = g_render->texture_capture(t.h, &req);
        if (asked != KILN_OK) {
            info = KilnRenderTextureInfo{};
            info.size = sizeof info;
            g_render->texture_info(t.h, &info);
            if (asked == KILN_ERR_UNAVAILABLE) return fail(code::kUnavailable, render_why("kiln.render refused the capture", info.refusal, info));
            return fail(code::kUnavailable, "kiln.render did not take the capture request (error " + std::to_string(asked) + ")");
        }

        // wait for the picture: Kiln's next overlay frame copies it (and its pixels) in
        const uint64_t wait_from = GetTickCount64();
        for (;;) {
            if (cancel_) return fail(code::kUnavailable, "the bridge is stopping");
            info = KilnRenderTextureInfo{};
            info.size = sizeof info;
            if (g_render->texture_info(t.h, &info) != KILN_OK) return fail(code::kUnavailable, "kiln.render lost the texture during the capture");
            if (info.state == KILN_RENDER_TEXTURE_ENDED)
                return fail(code::kUnavailable, render_why("the capture ended", info.reason, info));
            if (info.state == KILN_RENDER_TEXTURE_FAILED || info.state == KILN_RENDER_TEXTURE_UNAVAILABLE)
                return fail(code::kUnavailable, render_why("the capture failed", info.reason, info));
            // the overlay could not record the queued capture (overlay off, swapchain unreadable or of a format it cannot blit):
            // kiln.render drops it and says why, so there is nothing to wait for
            if (info.refusal != KILN_RENDER_TEXTURE_OK && !(info.flags & KILN_RENDER_TEXTURE_PENDING))
                return fail(code::kUnavailable, render_why("kiln.render dropped the capture", info.refusal, info));
            uint32_t gen = 0;
            if (!session_generation(&gen) || gen != gen0) return fail(code::kUnavailable, "the world changed during the capture: no picture was written");
            if ((info.flags & KILN_RENDER_TEXTURE_PIXELS) && info.captures >= 1) break;
            if (GetTickCount64() - wait_from >= kShotFrameMs) {
                std::string why = "the picture did not arrive within " + std::to_string(kShotFrameMs / 1000) + " s (Kiln's overlay draws it at a frame; state " +
                                  std::to_string(info.state) + ", flags " + std::to_string(info.flags) + ", captures " + std::to_string(info.captures);
                if (info.state == KILN_RENDER_TEXTURE_READY && !(info.flags & KILN_RENDER_TEXTURE_PIXELS))
                    why += "; captured, but kiln.render made no read-back pixels";
                const size_t n = strnlen(info.detail, sizeof info.detail);
                if (n) why += "; " + std::string(info.detail, n);
                return fail(code::kTimeout, why + ")");
            }
            Sleep(10);
        }
        if (info.width == 0 || info.height == 0)
            return fail(code::kUnavailable, "kiln.render reports a picture of size 0: no file is written");
        if (info.width > kRenderMaxSide || info.height > kRenderMaxSide)
            return fail(code::kUnavailable, "kiln.render reports a picture of " + std::to_string(info.width) + "x" + std::to_string(info.height) +
                                                ", over its own limit of 4096 a side: no file is written");
        if (info.width != tex.w || info.height != tex.h)
            return fail(code::kUnavailable, "kiln.render's picture is " + std::to_string(info.width) + "x" + std::to_string(info.height) +
                                                ", not the " + std::to_string(tex.w) + "x" + std::to_string(tex.h) + " asked for");

        // read it
        const size_t want = size_t{tex.w} * tex.h * 4;
        std::vector<uint8_t> pixels(want);
        size_t got = 0;
        const KilnResult read = g_render->texture_read(t.h, pixels.data(), pixels.size(), &got);
        if (read == KILN_ERR_BUFFER_TOO_SMALL)
            return fail(code::kUnavailable, "kiln.render's read-back is " + std::to_string(got) + " bytes, more than the " + std::to_string(want) + " asked for");
        if (read == KILN_ERR_UNAVAILABLE) return fail(code::kUnavailable, "kiln.render said the pixels were ready, but texture_read has none");
        if (read != KILN_OK) return fail(code::kUnavailable, "kiln.render's texture_read failed (error " + std::to_string(read) + ")");
        if (got != want)
            return fail(code::kUnavailable, "short read: kiln.render gave " + std::to_string(got) + " of " + std::to_string(want) + " bytes");
        {  // the world and the texture must still be the ones the pixels came from
            uint32_t gen = 0;
            info = KilnRenderTextureInfo{};
            info.size = sizeof info;
            if (!session_generation(&gen) || gen != gen0) return fail(code::kUnavailable, "the world changed during the capture: no picture was written");
            if (g_render->texture_info(t.h, &info) != KILN_OK || info.state == KILN_RENDER_TEXTURE_ENDED ||
                info.state == KILN_RENDER_TEXTURE_FAILED || info.state == KILN_RENDER_TEXTURE_UNAVAILABLE)
                return fail(code::kUnavailable, render_why("the texture ended while it was read", info.reason, info));
        }
        t.release();  // the GPU side is not needed any more

        return finish(opt, std::move(pixels), tex, hdr, t0);
    }

    // Everything after the read: no kiln.render call, no game thread.
    ShotResult finish(const ShotOptions& opt, std::vector<uint8_t> pixels, PictureSize size, bool hdr, uint64_t t0) {
        const PictureSize out = scaled_size(size.w, size.h, opt.max_width);
        if (out.w != size.w || out.h != size.h) {
            pixels = box_downscale(pixels.data(), size.w, size.h, out.w, out.h);
            size = out;
        }
        if (pixels.size() != size_t{size.w} * size.h * 4) return fail(code::kUnavailable, "the picture could not be scaled");
        const std::vector<uint8_t> png = png_rgba(size.w, size.h, pixels.data(), pixels.size());
        if (png.empty()) return fail(code::kUnavailable, "the picture could not be made into a PNG");
        if (cancel_) return fail(code::kUnavailable, "the bridge is stopping");
        if (GetTickCount64() - t0 >= kShotBackstopMs) return fail(code::kTimeout, "the picture was not ready to write within 30 s");

        std::wstring dir;
        std::string why;
        bool refused = false;
        HANDLE guard = open_screens_folder(&dir, &why, &refused);
        if (guard == INVALID_HANDLE_VALUE) return fail(refused ? code::kRefused : code::kUnavailable, why);
        std::wstring path;
        bool written = false;
        for (int tries = 0; tries < 100 && !written; ++tries) {
            SYSTEMTIME t{};
            GetSystemTime(&t);
            const ShotStamp stamp{t.wYear * 10000u + t.wMonth * 100u + t.wDay, t.wHour * 10000u + t.wMinute * 100u + t.wSecond,
                                  ++counter_};
            path = join_folder(dir, to_wide(shot_file_name(stamp)).c_str());
            if (path.empty()) break;
            written = write_file_atomic(path, png.data(), png.size(), false);
            if (!written && !is_link_or_folder(path) && !exists(path)) break;  // not a name that is taken: a real failure
        }
        if (written && GetTickCount64() - t0 >= kShotBackstopMs) {  // answered "timeout" already: leave nothing behind
            DeleteFileW(path.c_str());
            CloseHandle(guard);
            return fail(code::kTimeout, "the file took too long to write (30 s in all): it was taken away again");
        }
        if (written) prune_screens(dir);
        CloseHandle(guard);
        if (!written) return fail(code::kUnavailable, "the picture could not be written to kiln/state/devbridge-screens");
        ShotResult r;
        r.ok = true;
        r.path = to_utf8(path);
        r.width = size.w;
        r.height = size.h;
        r.hdr = hdr;
        r.overlay = false;
        if (opt.overlay)
            r.note = "Kiln's capture never has Kiln's overlay in it (windows, HUD lines, drawings): the picture is the game's own, "
                     "8-bit sRGB; ask with overlay false to say so";
        say(KILN_LOG_INFO, "dev bridge: screenshot " + r.path + " (" + std::to_string(r.width) + "x" + std::to_string(r.height) + ")");
        return r;
    }
};

// Why screenshot is off in this process, or "" when it can be taken: the plugin needs the client, kiln.render v6's texture
// calls and kiln.ui's status (the picture's size), each slot checked against its table's header.size.
std::string shot_unavailable_reason() {
    if (g_side != KILN_SIDE_CLIENT) return "a dedicated server has no screen";
    if (!g_render) return "kiln.render is not here (kiln-ui is not loaded)";
    if (g_render->header.size < offsetof(KilnRenderApi, texture_status) + sizeof(void*))
        return "this kiln.render is older than v6: it has no render textures";
    if (!g_render->texture_create || !g_render->texture_capture || !g_render->texture_info || !g_render->texture_read ||
        !g_render->texture_release || !g_render->texture_status)
        return "this kiln.render lacks a render texture call";
    if (!g_ui || g_ui->header.size < offsetof(KilnUiApi, status) + sizeof(void*) || !g_ui->status)
        return "kiln.ui is not here: the game's picture size is not known";
    return "";
}

// ---- the plugin ----

struct Bridge {
    std::unique_ptr<Service> service;  // declared before pipe: ~PipeServer stops its thread before the service goes
    PipeServer pipe;
    ConsoleRunner console;
    ShotRunner shots;
    HANDLE stop_ev = nullptr;
    HANDLE worker = nullptr;
    std::atomic<uint64_t> quit_at{0};
    std::wstring log_path, info_path;
    std::wstring pipe_name;
    std::atomic<bool> info_written{false};  // the pipe thread's stop handler reads it
};
Bridge* g_bridge = nullptr;  // lives for the process once started

// The game's main window, to ask it to close: visible, top level, ours; the game's own class first (as EMF finds it).
struct WindowSearch {
    HWND best = nullptr;
    bool best_is_game = false;
};
BOOL CALLBACK window_of_ours(HWND w, LPARAM p) {
    auto* s = reinterpret_cast<WindowSearch*>(p);
    DWORD pid = 0;
    GetWindowThreadProcessId(w, &pid);
    if (pid != GetCurrentProcessId() || !IsWindowVisible(w) || GetWindow(w, GW_OWNER)) return TRUE;
    wchar_t cls[64] = {};
    GetClassNameW(w, cls, 64);
    const bool game = wcscmp(cls, L"localWindowClass") == 0;
    if (!s->best || (game && !s->best_is_game)) {
        s->best = w;
        s->best_is_game = game;
    }
    return TRUE;
}
HWND game_main_window() {
    WindowSearch s;
    EnumWindows(window_of_ours, reinterpret_cast<LPARAM>(&s));
    return s.best;
}

// kiln.ui.gamehud's table, looked up when a hud command asks (the service may come up after this plugin); NULL where Kiln has none.
const KilnUiGameHudApi* hud_table() {
    const void* t = g_api ? g_api->service(KilnStr{KILN_UI_GAMEHUD_SERVICE, std::strlen(KILN_UI_GAMEHUD_SERVICE)}, KILN_UI_GAMEHUD_VERSION) : nullptr;
    return static_cast<const KilnUiGameHudApi*>(t);
}

// kiln.ui.playerbars' table, looked up when a bars command asks; NULL where Kiln has none.
const KilnUiPlayerBarsApi* bars_table() {
    const void* t = g_api ? g_api->service(KilnStr{KILN_UI_PLAYERBARS_SERVICE, std::strlen(KILN_UI_PLAYERBARS_SERVICE)}, KILN_UI_PLAYERBARS_VERSION) : nullptr;
    return static_cast<const KilnUiPlayerBarsApi*>(t);
}

Refusal quit_source() {
    if (g_side == KILN_SIDE_SERVER)
        return Refusal{code::kUnavailable, "the dedicated server is stopped in its own window, not through the bridge"};
    if (!game_main_window()) return Refusal{code::kUnavailable, "the game's window was not found"};
    g_bridge->quit_at = GetTickCount64() + 300;  // the reply goes out first
    return {};
}

void bridge_poll() {
    Bridge& b = *g_bridge;
    if (const uint64_t at = b.quit_at.load(); at && GetTickCount64() >= at) {
        b.quit_at = 0;
        if (HWND w = game_main_window()) {
            say(KILN_LOG_INFO, "dev bridge: quit: asking the game to close");
            PostMessageW(w, WM_CLOSE, 0, 0);
        }
    }
    if (g_game_menu.poll) g_game_menu.poll();
    b.service->poll();
}

DWORD WINAPI worker_main(void*) {
    Bridge& b = *g_bridge;
    while (WaitForSingleObject(b.stop_ev, kWorkerMs) == WAIT_TIMEOUT) {
        for (int i = 0; i < 16 && tail_log_once(b.log_path); ++i) {  // a big backlog goes at once, not 256 KiB per 100 ms
        }
        b.console.poll();
    }
    return 0;
}

HelloInfo hello_info() {
    HelloInfo h;
    const KilnStr v = g_api->version();
    h.kiln_version.assign(v.ptr ? v.ptr : "", v.ptr ? v.len : 0);
    h.bridge_version = kBridgeVersion;
    h.api_version = KILN_ABI_VERSION;
    h.dedicated = g_side == KILN_SIDE_SERVER;
    h.pid = GetCurrentProcessId();
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    if (g_api->build_info(&bi) == KILN_OK) {
        h.exe_sha256 = bi.exe_sha256;
        h.verified = bi.verified != 0;
        h.hooks_enabled = bi.hooks_enabled != 0;
    }
    return h;
}

// The info file is taken away at a normal exit of the process (std::atexit, as the core does for its debug descriptor);
// a killed game leaves it, and a client checks the pipe's server process against its pid. The path sits in a static buffer.
wchar_t g_info_exit_path[32768] = {};
void remove_info_at_exit() {
    if (g_info_exit_path[0]) DeleteFileW(g_info_exit_path);
}
void remove_info_at_exit_on(const std::wstring& path) {
    static bool registered = false;
    if (path.size() >= sizeof g_info_exit_path / sizeof g_info_exit_path[0]) return;
    std::wmemcpy(g_info_exit_path, path.c_str(), path.size() + 1);
    if (!registered) {
        registered = true;
        std::atexit(&remove_info_at_exit);
    }
}

// Off, with the reason in kiln.log and in the capability row.
void stay_off(const std::string& why) {
    say(KILN_LOG_WARN, "dev bridge: off (" + why + ")");
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}

void start_bridge() {
    const std::wstring user = current_user_sid();
    if (user.empty()) return stay_off("this user's SID could not be read");
    // Every folder the bridge reads or writes must be one Kiln named (an absolute path); with none, it stays off rather than
    // use a path relative to the current directory. The console folder must not be a link: the sweep deletes files in it.
    const std::wstring log_path = kiln_path(KILN_PATH_LOGS, L"kiln.log");
    const std::wstring console_dir = kiln_path(KILN_PATH_CONTROL, L"console\\");
    if (log_path.empty()) return stay_off("Kiln did not name its logs folder");
    if (console_dir.empty()) return stay_off("Kiln did not name its control folder");
    if (!folder_is_plain(console_dir)) return stay_off("kiln/control/console is a link or not a folder");
    auto* b = new Bridge();  // lives for the process
    g_bridge = b;
    b->pipe_name = bridge_pipe_name(GetCurrentProcessId());
    b->log_path = log_path;
    // no state folder (or a link): no info file, and the bridge still runs (the log says so)
    const std::wstring state_dir = folder(KILN_PATH_STATE);
    if (folder_is_plain(state_dir)) b->info_path = join_folder(state_dir, L"devbridge.txt");
    b->console.set_dir(console_dir);
    b->console.sweep_stale();

    // load_world and state.character need the game's own menu code: only when Kiln qualifies this build (sigdb feature
    // devbridge.load_world), and only now that the bridge is on. Not qualified: nothing is hooked or read.
    {
        GameMenuParams gp;
        gp.api = g_api;
        gp.owner = g_owner;
        gp.log = [](int level, const std::string& text) { say(level, text); };
        gp.client = g_client;
        std::string why;
        switch (game_menu_start(gp, &g_game_menu, &why)) {
            case GameMenuResult::Started:
                say(KILN_LOG_INFO, "dev bridge: load_world: on (the main menu's functions are hooked; the guard acts only during a load_world)");
                break;
            case GameMenuResult::NotQualified:
                say(KILN_LOG_INFO, "dev bridge: load_world: off (" + why + ")");
                break;
            case GameMenuResult::Refused:
                say(KILN_LOG_WARN, "dev bridge: load_world: off, nothing hooked (" + why + ")");
                break;
        }
    }
    Sources src;
    src.hello = hello_info();
    src.now_ms = [] { return static_cast<uint64_t>(GetTickCount64()); };
    src.console = [b](const std::string& text, uint32_t timeout_ms, std::function<void(ConsoleResult)> done) {
        b->console.submit(text, timeout_ms, std::move(done));
    };
    src.state = [](std::function<void(std::string)> done) { done(state_json(read_state())); };
    src.mods = [] { return read_mods_members(); };
    src.log = &g_ring;
    src.world_running = world_running;
    src.player_exists = player_exists;
    src.quit = quit_source;
    // hud_parts and hud_edit run on the pipe thread, as every command here does: prepare installs its taps once (briefly stopping
    // the game's other threads, as the game-menu hooks above do) and the rest is the table's own thread-safe calls
    if (g_side == KILN_SIDE_CLIENT) {
        src.hud_parts = [] { return hud_parts_answer(hud_table()); };
        src.hud_edit = [](const std::vector<KilnUiGameHudPartEdit>& edits) { return hud_edit_answer(hud_table(), edits); };
        // bars_state and bars_edit the same way: the first bars_edit installs the bar edits' taps (one briefly stopping the other threads)
        src.bars_state = [] { return bars_state_answer(bars_table()); };
        src.bars_edit = [](const BarsRequest& request) { return bars_edit_answer(bars_table(), request.owner_plugin ? g_owner : KilnOwner{0}, request); };
    }
    src.load_world = g_game_menu.load_world;
    src.shot_unavailable = shot_unavailable_reason();
    src.shot_start = [b](const ShotOptions& opt, std::function<void(const ShotResult&)> done) { return b->shots.start(opt, std::move(done)); };
    Output out;
    out.send = [b](ClientId c, std::string line, bool droppable) { b->pipe.send(c, std::move(line), droppable); };
    out.disconnect = [b](ClientId c) { b->pipe.disconnect(c); };
    b->service = std::make_unique<Service>(std::move(src), std::move(out));

    PipeHandler h;
    h.connected = [b](ClientId c) {
        b->service->on_connect(c);
        say(KILN_LOG_INFO, "dev bridge: client " + std::to_string(c) + " connected");
    };
    h.refused = [](const std::string& why) { say(KILN_LOG_WARN, "dev bridge: refused a client: " + why); };
    h.stopped = [b](const std::string& why) {
        game_menu_stop();
        say(KILN_LOG_WARN, "dev bridge: stopped (" + why + ")");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "stopped: " + why);
        if (b->info_written) DeleteFileW(b->info_path.c_str());
    };
    h.line = [b](ClientId c, std::string_view line) { b->service->on_line(c, line); };
    h.too_long = [b](ClientId c) { b->service->on_too_long(c); };
    h.disconnected = [b](ClientId c) {
        b->service->on_disconnect(c);
        say(KILN_LOG_INFO, "dev bridge: client " + std::to_string(c) + " left");
    };
    h.poll = bridge_poll;
    std::string why;
    // pipe_sddl is empty without the user's or the integrity level's SID, and start() refuses an empty descriptor: no pipe
    if (!b->pipe.start(b->pipe_name, pipe_sddl(user, current_integrity_sid()), h, kMaxLineIn, kMaxClients, &why)) {
        game_menu_stop();
        return stay_off(why);
    }
    g_ring.set_notify([b] { b->pipe.wake(); });  // followers get new lines soon
    for (int i = 0; i < 32 && tail_log_once(b->log_path); ++i) {  // the lines so far are in the ring before the first client
    }
    b->stop_ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    b->worker = b->stop_ev ? CreateThread(nullptr, 0, worker_main, nullptr, 0, nullptr) : nullptr;
    if (!b->worker) say(KILN_LOG_WARN, "dev bridge: the worker thread could not start: log and console are off");
    bool info_ok = false;
    if (!b->info_path.empty()) info_ok = write_file_atomic(b->info_path, bridge_info_text(b->pipe_name, GetCurrentProcessId()), true);
    if (info_ok) {
        b->info_written = true;
        remove_info_at_exit_on(b->info_path);
    }
    say(KILN_LOG_WARN, "dev bridge: on, pipe " + to_utf8(b->pipe_name) +
                           (info_ok ? " (kiln/state/devbridge.txt)" : " (kiln/state/devbridge.txt could not be written)") +
                           "; this Windows user only, up to " + std::to_string(kMaxClients) + " clients; a developer tool, never leave it on");
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "on: " + to_utf8(b->pipe_name));
}

void KILN_CALL on_ready(void*) {
    if (const void* t = g_api->service(KilnStr{KILN_CAPS_SERVICE, std::strlen(KILN_CAPS_SERVICE)}, KILN_CAPS_VERSION)) g_caps = static_cast<const KilnCapsApi*>(t);
    if (const void* t = g_api->service(KilnStr{KILN_CLIENT_SERVICE, std::strlen(KILN_CLIENT_SERVICE)}, KILN_CLIENT_VERSION)) {
        const auto* client = static_cast<const KilnClientApi*>(t);
        if (client->header.size >= offsetof(KilnClientApi, state) + sizeof(client->state) && client->state) g_client = client;
    }
    if (const void* t = g_api->service(KilnStr{KILN_PLAYERS_SERVICE, std::strlen(KILN_PLAYERS_SERVICE)}, KILN_PLAYERS_VERSION)) g_players = static_cast<const KilnPlayersApi*>(t);
    if (const void* t = g_api->service(KilnStr{KILN_RENDER_SERVICE, std::strlen(KILN_RENDER_SERVICE)}, 1)) g_render = static_cast<const KilnRenderApi*>(t);
    if (const void* t = g_api->service(KilnStr{KILN_UI_SERVICE, std::strlen(KILN_UI_SERVICE)}, 1)) g_ui = static_cast<const KilnUiApi*>(t);
    if (const void* t = g_api->service(KilnStr{KILN_TIME_SERVICE, std::strlen(KILN_TIME_SERVICE)}, 1)) g_time = static_cast<const KilnTimeApi*>(t);
    if (!g_path_problem.empty()) {  // Kiln did not name a folder the switch needs: off, and not for policy
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, g_path_problem);
        return;
    }
    if (!g_switch.on()) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, why_off(g_switch));
        return;
    }
    start_bridge();
}

void KILN_CALL on_unload(void*) {
    Bridge* b = g_bridge;
    if (!b) return;
    if (b->stop_ev) SetEvent(b->stop_ev);
    b->shots.stop();  // a picture in the making is dropped (its answer goes out through the pipe, which still runs)
    if (b->worker) WaitForSingleObject(b->worker, 1000);
    if (g_render && g_render->header.size >= offsetof(KilnRenderApi, texture_status) + sizeof(void*) && g_render->texture_clear)
        g_render->texture_clear(g_owner);
    b->console.cancel_all();
    b->pipe.stop(1000);
    game_menu_stop(/*unloading=*/true);
    if (b->info_written.exchange(false)) DeleteFileW(b->info_path.c_str());
    g_info_exit_path[0] = 0;  // taken away: nothing left for the exit handler
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (!api || api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, session) + sizeof(void*))
        return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    g_side = api->side();
    info->id = KilnStr{kId, std::strlen(kId)};
    info->version = KilnStr{kVersion, std::strlen(kVersion)};

    // The switch: kiln.json's "developer_debugging" and the marker file. Both, or nothing at all happens.
    // Without a folder Kiln named there is no path to look at: off, never a file of the current directory. kiln.json and the
    // marker must be plain files (not links, not folders).
    std::string text;
    const std::wstring kiln_json = kiln_path(KILN_PATH_KILN, L"kiln.json");
    const std::wstring marker = kiln_path(KILN_PATH_CONTROL, L"devbridge.on");
    if (kiln_json.empty() || marker.empty()) {
        g_path_problem = std::string("Kiln did not name its ") + (kiln_json.empty() ? "kiln" : "control") + " folder";
        say(KILN_LOG_WARN, "dev bridge: off (" + g_path_problem + ")");
    } else {
        const int got = read_text_file(kiln_json, 4u << 20, &text);
        if (got < 0) say(KILN_LOG_WARN, "dev bridge: kiln/kiln.json is not read (a link, a folder, unreadable or over 4 MiB): off");
        g_switch.developer_debugging = developer_debugging_from(got == 1 ? &text : nullptr, g_side == KILN_SIDE_CLIENT);
        g_switch.marker = is_plain_file(marker);
        if (!g_switch.marker && exists(marker))
            say(KILN_LOG_WARN, "dev bridge: kiln/control/devbridge.on is a folder or a link, not a file: off");
        if (!g_switch.on()) say(KILN_LOG_INFO, why_off(g_switch));
    }
    // on_ready is asked for in both cases: off, it only says why through kiln.caps and starts nothing
    if (info->size >= offsetof(KilnPluginInfo, on_ready) + sizeof(void*)) info->on_ready = &on_ready;
    if (info->size >= offsetof(KilnPluginInfo, on_unload) + sizeof(void*)) info->on_unload = &on_unload;
    return KILN_OK;
}
