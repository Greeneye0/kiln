// SPDX-License-Identifier: MIT
// gate: binder assets (VFX definitions: kiln.vfx's built resources are asset registry layers, each block a reference, declare_vfx_ref)
// kiln.vfx's builder in the game. The VFX system enumerates VFX, mesh and curve resources once, through the resource service kiln.assets
// answers, so everything has to be in place before that: this runs in on_ready, before the game's entry point. cook/ does the building and
// is the same code kiln-vfxcook runs offline; this file only finds the mods, checks this game and hands the result over.
//
// Order matters to the game. A blob is served before anything names it, and a VFX is put after the meshes and textures it names: a missing
// blob is fatal ("error streaming vfx mesh data", "error streaming vfx pipeline").
#include "kiln_mod_files.hpp"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "../assets/kiln_assets_internal.h"  // whose effect a served blob is, for the memory line
#include "boot.h"
#include "kiln_vfx_subsurface_internal.h"
#include "services/kiln_progress.h"
#include "cook/vfxcook.h"
#include "core.h"
#include "data_store_hook.h"
#include "expand_runtime.h"
#include "generated.h"
#include "pending.h"
#include "texture_pool_hook.h"
#include "pending_cleanup.h"
#include "kiln_boot_collector.hpp"
#include "ledger.h"
#include "lookup.h"
#include "model_missing.h"
#include "model_particle.h"
#include "resource_read.h"
#include "surface.h"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"
#include "services/kiln_capacity_util.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_profile.h"

namespace kvx {
namespace {

namespace fs = std::filesystem;
using kvb::Bytes;
using kvb::ojson;

const KilnApi* g_api = nullptr;
KilnOwner g_self = 0;
const KilnAssetsApi* g_assets = nullptr;

std::mutex g_mu;  // the state below, after on_ready
struct Built {
    uint64_t definition = 0;  // a hash of the block's JSON
    bool one_shot = false;    // it ends by itself, after `length`; else it runs until stopped
    kvb::PlayLength length;
    std::string name;         // <mod>:<block>, for messages
    uint64_t served = 0;      // a VFX: a hash of the VfxResource bytes kiln.assets serves
    uint32_t served_size = 0;
    bool decals = false;      // it draws ground decals
    bool grass = false;       // and one of them flattens grass (kiln_decal_grass)
};
std::map<kvb::Guid, Built> g_built;
uint32_t g_subsurface_count = 0;
std::set<kvb::Guid> g_foreign;  // Kiln VFX whose GUID the game's table resolves to other data: refused like unknown ones
std::atomic<int> g_own_checks{0};          // updates left to check that the game's table holds Kiln's own data for Kiln's VFX
std::atomic<bool> g_any_foreign{false};

uint64_t bytes_hash(const uint8_t* p, size_t n) {
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < n; ++i) h = (h ^ p[i]) * 1099511628211ull;
    return h;
}
std::string g_status = "{}";

// ---- reskins: materials of mods that draw in place of a game material ("replaces") ---------------------------------------------------
// Each is served as a kiln.assets override under an owner of its mod's ("vfx-reskin:<mod>"), never under kiln.vfx's own, so it goes away
// with the mod. Kiln.Blocks compiles the block when the mod loads and passes the mod's owner to define_json: that owner is watched, and
// when it is revoked (the mod unloads) the override is taken off and the next mod in the load order that replaces the same material, if
// any, is served instead. A reload attaches the new owner and serves it again. kiln.assets serves the bytes; the game keeps the copy of
// the material it loaded at start, so what is drawn changes back at the next start (docs/kiln/modding/materials.md).
struct Reskin {
    std::string mod, name;     // the mod and the material block, for messages
    kvb::Guid guid;            // the game material it replaces
    Bytes data;                // the RenderMaterialResource
    std::optional<kvb::MaterialEdit> edit;  // filled in once the game has the original bytes
    bool waiting = false;      // hold every replacement of an edited key until resources-ready
    bool skipped = false;      // no usable original: never put an empty override, even on reload
    size_t order = 0;          // the mod's place in the load order: the first one not released draws
    KilnOwner owner = 0;       // vfx-reskin:<mod>, what the override is served under
    KilnOwner watch = 0;       // the mod's own owner, once Kiln.Blocks compiled the block; 0 = not attached (boot only)
    bool served = false;       // kiln.assets has the override now
    bool released = false;     // the mod unloaded
    bool failed = false;       // kiln.assets refused it: no such game material
};
std::vector<Reskin> g_reskins;                 // under g_mu
std::map<std::pair<std::string, kvb::Guid>, uint64_t> g_reskin_defs;  // what was built at start, by mod and game material
std::map<std::string, KilnOwner> g_reskin_owners;
std::atomic<bool> g_reskin_watch{false};
KilnHandle g_reskin_tick = 0;  // one subscription for the process, including prepare retries
std::set<kvb::Guid> g_game_materials;  // original KFC keys only: resource_put accepts unknown overrides before binding
// Every material the boot build built, by mod and block: define_json takes a block of the same definition whose files still have the same
// bytes from here instead of decoding its textures again (kvb::MaterialRecord). Written once in on_ready, read under g_mu.
std::map<std::pair<std::string, std::string>, kvb::MaterialRecord> g_material_records;
// The same for the particle textures and shaders of effects (kvb::FileRecord): filled by the boot build, read by every define.
kvb::FileRecords g_file_records;
kvb::GameCounts g_game;
std::string g_skip_surfaces;  // why transparent materials are off this process (the boot's surface layouts), or empty; under g_mu after boot
std::string g_skip_decals;    // the same for ground decals (the config, the decal layouts, the decal list's bindings)
uint32_t g_skip_decals_reason = KILN_CAP_REASON_FAULTED;  // its capability reason: the config is policy
// Transparent surfaces the boot build served: (mod, block) -> {definition, tag, its linked hook}. A record's tag is what kiln.ui's surface pass
// tells them apart by, so a definition from code reports the served one; a new one takes a tag after them (pending: served from the next
// start). The hook is the one in this start's surface module (kiln.internal.vfx.surface): a definition from code whose hook is another
// (a changed file, one that passes now and didn't then) says the boot's hook draws until the next start. Under g_mu.
struct SurfaceServed {
    uint64_t definition = 0;
    uint32_t tag = 0;
    bool hook = false;
    kvb::ContentHash hook_hash{};
};
std::map<std::pair<std::string, std::string>, SurfaceServed> g_surface_tags;
uint32_t g_next_surface_tag = 1;
std::atomic<bool> g_off{false};           // the late check failed
std::atomic<bool> g_decals_off{false};    // the late check found the decal list's bindings changed: effects with decals are refused
std::atomic<bool> g_grass_off{false};     // or the grass list's: effects whose decals flatten grass are refused
std::atomic<bool> g_late_done{true};      // nothing to check until something was built
// Kiln's particle modules for this game's binding layout (cook/bindings.json): chosen in on_ready from the running build, used by every
// build of this process (boot and definitions from code), and what the late check compares the game's own list with. Under g_mu.
kvb::ModuleSet g_modules;

fs::path to_path(const std::string& utf8) { return fs::path(std::u8string(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size())); }
std::string to_utf8(const fs::path& p) {
    const std::u8string s = p.u8string();
    return std::string(reinterpret_cast<const char*>(s.data()), s.size());
}

std::string api_path(int32_t kind) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(kind, buf, sizeof buf, &n) != KILN_OK || n >= sizeof buf) return "";
    return std::string(buf, n);
}

bool read_all(const std::string& utf8, Bytes* out, std::string* why) {
    std::error_code ec;
    const fs::path p = to_path(utf8);
    const auto size = fs::file_size(p, ec);
    if (ec) {
        *why = kvb::kNotInMod;
        return false;
    }
    std::ifstream f(p, std::ios::binary);
    if (!f) {
        *why = "can't open it";
        return false;
    }
    out->resize(static_cast<size_t>(size));
    f.read(reinterpret_cast<char*>(out->data()), static_cast<std::streamsize>(out->size()));
    if (!f) {
        *why = "can't read it";
        return false;
    }
    return true;
}

std::string read_text(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(f), {});
}

// kiln/data/vfx/cache/<key>.tex: {ContentHash of the chain, the chain}. An entry that doesn't check out is rebuilt.
kvb::TextureCache disk_cache() {
    kvb::TextureCache c;
    const std::string data = api_path(KILN_PATH_DATA);
    if (data.empty()) return c;
    const fs::path dir = to_path(data) / L"vfx" / L"cache";
    c.get = [dir](const std::string& key, Bytes* out) {
        Bytes raw;
        std::string why;
        if (!read_all(to_utf8(dir / to_path(key + ".tex")), &raw, &why) || raw.size() < 16) return false;
        kvb::ContentHash want;
        std::memcpy(&want, raw.data(), 16);
        if (want != kvb::content_hash(raw.data() + 16, raw.size() - 16)) return false;
        out->assign(raw.begin() + 16, raw.end());
        return true;
    };
    c.put = [dir](const std::string& key, const Bytes& chain) {
        const kvb::ContentHash h = kvb::content_hash(chain.data(), chain.size());
        static std::mutex writing;  // the cook puts from several threads, and two of them may have the same key
        std::lock_guard lk(writing);
        std::error_code ec;
        fs::create_directories(dir, ec);
        const fs::path tmp = dir / to_path(key + ".tmp");
        {
            std::ofstream f(tmp, std::ios::binary);
            if (!f) return;
            f.write(reinterpret_cast<const char*>(&h), 16);
            f.write(reinterpret_cast<const char*>(chain.data()), static_cast<std::streamsize>(chain.size()));
        }
        fs::rename(tmp, dir / to_path(key + ".tex"), ec);
        if (ec) fs::remove(tmp, ec);
    };
    return c;
}

// An open handle, closed on scope exit.
struct OwnedHandle {
    HANDLE h = INVALID_HANDLE_VALUE;
    explicit OwnedHandle(HANDLE x) : h(x) {}
    OwnedHandle(const OwnedHandle&) = delete;
    OwnedHandle& operator=(const OwnedHandle&) = delete;
    ~OwnedHandle() {
        if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    }
    bool ok() const { return h != INVALID_HANDLE_VALUE; }
};

HANDLE open_for_read(const fs::path& p, bool folder) {
    return CreateFileW(p.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                       folder ? FILE_FLAG_BACKUP_SEMANTICS : FILE_ATTRIBUTE_NORMAL, nullptr);
}

// Where an opened handle really is (links and junctions resolved); empty when it cannot be told.
std::wstring final_path(HANDLE h) {
    std::wstring out(512, L'\0');
    for (int attempt = 0; attempt < 2; ++attempt) {
        const DWORD n = GetFinalPathNameByHandleW(h, out.data(), static_cast<DWORD>(out.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        if (n == 0) return {};
        if (n < out.size()) {
            out.resize(n);
            return out;
        }
        out.resize(n + 1);
    }
    return {};
}

// A link, junction or other reparse point on the way from the mod's folder down to `p` (the folders below the mod's and `p`).
bool reparse_on_the_way(const fs::path& mod, const fs::path& p) {
    const fs::path rel = p.lexically_relative(mod);  // the path as built from the mod's folder: no link is followed here
    if (rel.empty()) return true;
    fs::path at = mod;
    for (const fs::path& part : rel) {
        if (part == L"..") return true;
        at /= part;
        const DWORD a = GetFileAttributesW(at.c_str());
        if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_REPARSE_POINT)) return true;
    }
    return false;
}

// The JSON files of blocks/ and blocks/generated/, bounded by generated.h and read from their opened handles.
// Folder mods follow user/mod-manager links, even outside the mod. Package content retains final-path containment
// and reparse checks. Size, count and depth limits are the same for both kinds of content.
// `refused`: each file or folder left out, "<prefix>/<file>: <why>" (a boot generation's required mod is refused for the first).
// `package`: package content (`root` is the final path of its folder); a folder mod passes false and an empty `root`.
void add_limited(const fs::path& mod, bool package, const std::wstring& root, const fs::path& folder, const char* prefix,
                 const kvx_generated::Limits& lim, kvb::ModInput* m, std::vector<std::string>* refused = nullptr) {
    const auto left_out = [&](const std::string& what, const std::string& why) {
        if (refused) refused->push_back(what + ": not read: " + why);
    };
    std::error_code ec;
    if (!fs::is_directory(folder, ec)) return;
    {
        OwnedHandle dh(open_for_read(folder, true));
        if (!dh.ok()) {
            left_out(std::string(prefix) + "/", "it cannot be opened");
            return;
        }
        if (package && (!kvx_generated::path_inside(root, final_path(dh.h)) || !kiln::mod_files::plain_package_path(mod, folder))) {
            KV_W("vfx: %s: %s/ is a link or reparse point, or leads outside the mod's folder: not read", m->id.c_str(), prefix);
            left_out(std::string(prefix) + "/", "a link or reparse point, or it leads outside the mod's folder");
            return;
        }
    }
    std::vector<fs::path> files;
    size_t entries = 0;
    bool over = false;
    for (auto it = fs::directory_iterator(folder, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        if (++entries > lim.entries) {
            over = true;
            break;
        }
        if (!kvx_generated::block_json(it->path().filename().native())) continue;
        files.push_back(it->path());
        if (files.size() > lim.files) {
            over = true;
            break;
        }
    }
    if (over) {
        KV_W("vfx: %s: %s/ has more than %zu JSON files (or more than %zu entries): none of it is read", m->id.c_str(), prefix,
             lim.files, lim.entries);
        left_out(std::string(prefix) + "/", "more than " + std::to_string(lim.files) + " JSON files or " + std::to_string(lim.entries) + " entries");
        return;
    }
    std::sort(files.begin(), files.end());
    size_t n = 0;
    uint64_t total = 0;
    for (const fs::path& f : files) {
        const std::string name = to_utf8(f.filename());
        const std::string what = std::string(prefix) + "/" + name;
        OwnedHandle fh(open_for_read(f, false));
        if (!fh.ok()) {
            KV_W("vfx: %s: %s: not read: it cannot be opened", m->id.c_str(), what.c_str());
            left_out(what, "it cannot be opened");
            continue;
        }
        if (package && (!kvx_generated::path_inside(root, final_path(fh.h)) || !kiln::mod_files::plain_package_path(mod, f))) {
            KV_W("vfx: %s: %s/%s: not read: a link or reparse point, or it leads outside the mod's folder", m->id.c_str(), prefix, name.c_str());
            left_out(what, "a link or reparse point, or it leads outside the mod's folder");
            continue;
        }
        LARGE_INTEGER size{};
        if (!GetFileSizeEx(fh.h, &size) || size.QuadPart < 0) {
            left_out(what, "its size cannot be read");
            continue;
        }
        const uint64_t bytes = static_cast<uint64_t>(size.QuadPart);
        if (const char* why = kvx_generated::refusal(lim, n, bytes, total)) {
            KV_W("vfx: %s: %s/%s: not read: %s (%llu bytes; limits: %zu files, %llu bytes each, %llu in all)", m->id.c_str(), prefix,
                 name.c_str(), why, static_cast<unsigned long long>(bytes), lim.files, static_cast<unsigned long long>(lim.file_bytes),
                 static_cast<unsigned long long>(lim.total_bytes));
            left_out(what, why);
            continue;
        }
        std::string text(static_cast<size_t>(bytes), '\0');
        uint64_t got = 0;
        while (got < bytes) {
            DWORD part = 0;
            const DWORD want = static_cast<DWORD>(bytes - got < (1u << 20) ? bytes - got : (1u << 20));
            if (!ReadFile(fh.h, text.data() + got, want, &part, nullptr) || part == 0) break;
            got += part;
        }
        char extra = 0;
        DWORD more = 0;
        if (got != bytes || (ReadFile(fh.h, &extra, 1, &more, nullptr) && more != 0)) {
            KV_W("vfx: %s: %s/%s: not read: it changed while it was read", m->id.c_str(), prefix, name.c_str());
            left_out(what, "it changed while it was read");
            continue;
        }
        if (!kvx_generated::depth_ok(text, lim.depth)) {
            KV_W("vfx: %s: %s/%s: not read: nested deeper than %d", m->id.c_str(), prefix, name.c_str(), lim.depth);
            left_out(what, "nested deeper than " + std::to_string(lim.depth));
            continue;
        }
        ++n;
        total += bytes;
        m->documents.emplace_back(std::string(prefix) + "/" + name, std::move(text));
    }
}

// Pending replay uses the cooker's existing final-handle containment/reparse checks, with its own quota.
// `only`: these files of it (kvx_pending::read).
void add_pending(const fs::path& root, kvb::ModInput* m, kvx_pending::Budget& budget, const std::vector<std::string>* only = nullptr) {
    const auto reject = [&](const fs::path& path, const std::string& why) {
        static std::mutex mu;
        static std::set<fs::path> warned;
        bool say = false;
        { std::lock_guard lk(mu); if (warned.size() < kvx_pending::kEntries) say = warned.insert(path).second; }
        if (say) KV_W("vfx: %s: pending/%s: not read: %s", m->id.c_str(), to_utf8(path.lexically_relative(root)).c_str(), why.c_str());
    };
    if (!ledger::valid_mod(m->id)) { reject(root, "invalid mod id"); return; }
    const fs::path folder = root / to_path(m->id);
    std::error_code ec;
    const auto folder_status = fs::symlink_status(folder,ec);
    if (ec == std::errc::no_such_file_or_directory || folder_status.type() == fs::file_type::not_found) return;
    if (ec || fs::is_symlink(folder_status)) { reject(folder,"linked or uninspectable pending folder"); return; }
    const DWORD attrs = GetFileAttributesW(root.c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_REPARSE_POINT) || reparse_on_the_way(root, folder)) {
        reject(folder,"link, reparse point or uninspectable pending folder"); return;
    }
    OwnedHandle rh(open_for_read(root,true));
    const std::wstring final = rh.ok() ? final_path(rh.h) : std::wstring();
    if(final.empty()){reject(root,"pending root cannot be opened");return;}
    auto files = kvx_pending::read(root,folder,budget,[&](const fs::path& path,size_t max,std::string* text,std::string* why) {
        OwnedHandle fh(CreateFileW(path.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,
                                  FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        LARGE_INTEGER size{};
        if(!fh.ok() || !GetFileInformationByHandle(fh.h,&info) || (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DIRECTORY)) ||
           GetFileType(fh.h)!=FILE_TYPE_DISK || !kvx_generated::path_inside(final,final_path(fh.h)) || reparse_on_the_way(root,path)) {
            *why="link, reparse point, non-file or path outside pending root";return false;
        }
        if(!GetFileSizeEx(fh.h,&size) || size.QuadPart<0 || uint64_t(size.QuadPart)>max){*why="file exceeds pending file/total byte bound, or size is unreadable";return false;}
        text->resize(static_cast<size_t>(size.QuadPart));DWORD got=0,more=0;char extra;
        if(!ReadFile(fh.h,text->data(),static_cast<DWORD>(text->size()),&got,nullptr) || got!=text->size() ||
           !ReadFile(fh.h,&extra,1,&more,nullptr) || more || !kvx_generated::depth_ok(*text,64)) {
            *why="file changed, could not be read completely, or exceeds JSON depth 64";return false;
        }
        return true;
    },reject,only);
    for(auto& [name,text]:files) m->documents.emplace_back("pending/"+name,std::move(text));
}

// One mod's folder -> its input. false: nothing to do here.
// `boot`: a boot generation's prepare (chapter 08): a mod it excludes is left out; the mod's OnBoot documents (a blocks file's form) come after
// its data files and baked blocks and before what Kiln kept from code at an earlier start.
bool read_mod(const std::string& dir, const fs::path& pending_root, kvb::ModInput* m, const kiln::boot::Input* boot = nullptr, std::vector<BuildFailure>* failures = nullptr, kvx_pending::Budget* pending_budget = nullptr) {
    const fs::path d = to_path(dir);
    std::error_code ec;
    const fs::path manifest = d / L"kiln.mod.json";
    if (!fs::exists(manifest, ec) || (kiln::mod_files::package_content(g_api, d) && !kiln::mod_files::plain_package_path(d, manifest))) return false;
    const ojson j = kvb::parse_relaxed(read_text(manifest));
    if (j.is_discarded() || !j.is_object() || !j.contains("id") || !j["id"].is_string()) {
        KV_W("vfx: %s: kiln.mod.json has no id: its VFX blocks are skipped", dir.c_str());
        return false;
    }
    m->id = j["id"].get<std::string>();
    if (j.contains("name") && j["name"].is_string()) {  // goes into log lines: no line ends or other control bytes
        m->name = j["name"].get<std::string>();
        std::replace_if(m->name.begin(), m->name.end(), [](unsigned char c) { return c < 0x20; }, ' ');
    }
    m->dir = dir;
    m->side = j.value("side", "server");
    m->clients = j.value("clients", m->side == "server" ? "none" : "mod");
    if (boot && boot->out(m->id)) {
        KV_I("vfx: %s is out of the boot generation: its VFX and materials are not built", m->id.c_str());
        return false;
    }
    // the mod's own folder: its data files, then what Kiln.Sdk baked from its code (before what Kiln kept from code at an
    // earlier start, so a block of the same name in both is the mod's: the cook keeps the first), each with limits. Only
    // package content needs the folder's final path (generated.h, containment_root).
    const bool package = kiln::mod_files::package_content(g_api, d);
    const std::optional<std::wstring> root = kvx_generated::containment_root(package, [&] {
        OwnedHandle rh(open_for_read(d, true));
        return rh.ok() ? final_path(rh.h) : std::wstring();
    });
    // a required participant prepares strictly (kiln_boot_collector.hpp, entry_error): a file of its own left out refuses it
    std::vector<std::string> refused;
    if (!root) {
        KV_W("vfx: %s: the mod's folder cannot be opened to check where its files are: its blocks are not read", m->id.c_str());
        if (failures) failures->push_back({m->id, "vfx", "blocks", "kiln.vfx: the mod's folder cannot be opened: its blocks are not read"});
        kiln::boot::entry_error(boot, m->id, "vfx", "blocks", "kiln.vfx: the mod's folder cannot be opened: its blocks are not read");
    } else {
        add_limited(d, package, *root, d / L"blocks", "blocks", kvx_generated::kBlocks, m, &refused);
        add_limited(d, package, *root, d / L"blocks" / L"generated", "blocks/generated", kvx_generated::kGenerated, m, &refused);
    }
    if (failures)
        for (const auto& what : refused)
            failures->push_back({m->id, "vfx", what.substr(0, what.find(": not read")), "kiln.vfx: " + what});
    if (!refused.empty()) {
        const std::string what = refused.front();
        kiln::boot::entry_error(boot, m->id, "vfx", what.substr(0, what.find(": not read")), "kiln.vfx: " + what);
    }
    if (boot)
        for (const auto& b : boot->docs("vfx", m->id)) {
            if (!b.document.is_object())
                throw kiln::boot::Refusal(m->id, "vfx", b.key, "kiln.vfx: a boot document is not a blocks file (a JSON object)");
            m->documents.emplace_back("boot/" + b.key, b.document.dump());
        }
    kvx_pending::Budget local;
    if (!pending_root.empty()) add_pending(pending_root,m,pending_budget ? *pending_budget : local);
    return !m->documents.empty();
}

// Every mod folder in the load order: the profile's, and kiln/mods when no profile says otherwise. The rule kiln.assets uses for manifests.
std::vector<std::string> mod_folders() {
    std::vector<std::string> out;
    if (kiln::mod_files::read_strings(g_api, out)) return out;
    const auto* prof = static_cast<const KilnProfileApi*>(g_api->service(KilnStr{"kiln.profile", 12}, 1));
    bool scan_dropins = true;
    if (prof && prof->header.size >= KILN_PROFILE_API_V1_SIZE) {
        const uint32_t n = prof->count(KILN_PROFILE_KIND_KILN);
        for (uint32_t i = 0; i < n; ++i) {
            KilnProfileMod m{};
            m.size = sizeof m;
            if (prof->get(KILN_PROFILE_KIND_KILN, i, &m) == KILN_OK && m.enabled) out.emplace_back(m.path.ptr, m.path.len);
        }
        if (prof->mode() == KILN_PROFILE_ACTIVE || prof->mode() == KILN_PROFILE_ONCE) scan_dropins = (prof->dropins() & (1u << KILN_PROFILE_KIND_KILN)) != 0;
    }
    if (scan_dropins) {
        const std::string mods = api_path(KILN_PATH_MODS);
        std::error_code ec;
        std::vector<std::string> found;
        for (auto it = fs::directory_iterator(to_path(mods), ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
            std::error_code e2;
            if (it->is_directory(e2) && !fs::exists(it->path() / L".disabled", e2)) found.push_back(to_utf8(it->path()));
        }
        std::sort(found.begin(), found.end());
        for (std::string& f : found)
            if (std::find(out.begin(), out.end(), f) == out.end()) out.push_back(std::move(f));
    }
    return out;
}

// The models the installed mods' files name (model_claims.h): content packs, blocks files, and the cooked models assets.json
// ships. Model particles read it at the first model asked (model_particle.cpp), with read_mod's containment and limits.
kvx::mp::Installed installed_models(const std::set<std::string>& excluded) {
    kvx::mp::Installed out;
    for (const std::string& dir : mod_folders()) {
        try {
            const fs::path d = to_path(dir);
            std::error_code ec;
            const fs::path manifest = d / L"kiln.mod.json";
            const bool package = kiln::mod_files::package_content(g_api, d);
            if (!fs::exists(manifest, ec) || (package && !kiln::mod_files::plain_package_path(d, manifest))) continue;
            const ojson j = kvb::parse_relaxed(read_text(manifest));
            if (!j.is_object() || !j.contains("id") || !j["id"].is_string()) continue;
            kvb::ModInput files;
            files.id = j["id"].get<std::string>();
            if (excluded.count(files.id)) continue;
            const std::optional<std::wstring> root = kvx_generated::containment_root(package, [&] {
                OwnedHandle rh(open_for_read(d, true));
                return rh.ok() ? final_path(rh.h) : std::wstring();
            });
            if (!root) continue;
            add_limited(d, package, *root, d / L"content", "content", kvx_generated::kBlocks, &files);
            add_limited(d, package, *root, d / L"blocks", "blocks", kvx_generated::kBlocks, &files);
            add_limited(d, package, *root, d / L"blocks" / L"generated", "blocks/generated", kvx_generated::kGenerated, &files);
            for (const auto& [name, text] : files.documents) {
                const ojson doc = kvb::parse_relaxed(text);
                if (name.rfind("content/", 0) == 0) out.pack(doc);
                else out.blocks(files.id, doc);
            }
            const fs::path list = d / L"assets" / L"assets.json";
            const auto size = fs::file_size(list, ec);
            if (ec || size > kvx_generated::kBlocks.file_bytes || (package && !kiln::mod_files::plain_package_path(d, list))) continue;
            const std::string text = read_text(list);
            if (kvx_generated::depth_ok(text, kvx_generated::kBlocks.depth))
                out.manifest(to_utf8(d / L"assets"), kvb::parse_relaxed(text),
                             [&](const std::string& file) { return !package || kiln::mod_files::plain_package_path(d, to_path(file)); });
        } catch (const std::exception& e) {  // one mod's files: its own models draw once a world has learned them
            KV_W("vfx: %s: its files could not be read for its models: %s", dir.c_str(), e.what());
        }
    }
    return out;
}

// "shaders": false turns every mod's own particle module off (Kiln's sprite draws those particles); "skipShaderMods" lists mods to do that for.
// "decals": false turns ground decals off: no RenderDecal and no decal texture is served, and the rest of each effect plays.
void shader_switches(kvb::CookOptions* opt) {
    const std::string dir = api_path(KILN_PATH_CONFIG);
    if (dir.empty()) return;
    const ojson j = kvb::parse_relaxed(read_text(to_path(dir) / L"vfx.json"));
    if (j.is_discarded() || !j.is_object()) return;
    const auto on = j.find("shaders");
    if (on != j.end() && on->is_boolean() && !on->get<bool>()) opt->skip_shaders = true;
    const auto decals = j.find("decals");
    if (decals != j.end() && decals->is_boolean() && !decals->get<bool>()) opt->skip_decals = "kiln/config/vfx.json \"decals\": false";
    const auto list = j.find("skipShaderMods");
    if (list != j.end() && list->is_array())
        for (const ojson& v : *list)
            if (v.is_string()) opt->skip_shader_mods.insert(v.get<std::string>());
}

std::vector<std::string> skip_list() {
    std::vector<std::string> out;
    const std::string dir = api_path(KILN_PATH_CONFIG);
    if (dir.empty()) return out;
    const ojson j = kvb::parse_relaxed(read_text(to_path(dir) / L"vfx.json"));
    if (j.is_discarded() || !j.is_object()) return out;
    const auto it = j.find("skipMods");
    if (it == j.end() || !it->is_array()) return out;
    for (const ojson& v : *it)
        if (v.is_string()) out.push_back(v.get<std::string>());
    return out;
}

// The game's reflection in this process: the same reader kiln-vfxcook runs on the exe file.
kvb::ImageView own_image() {
    const auto* base = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    return kvb::ImageView{base, nt->OptionalHeader.SizeOfImage, reinterpret_cast<uint64_t>(base)};
}
std::string check_layouts() { return kvb::compare_layouts(kvb::read_layouts(own_image())); }
std::string check_material_layouts() { return kvb::compare_layouts(kvb::read_layouts(own_image(), kvb::material_layouts())); }
std::string check_surface_layouts() { return kvb::compare_layouts(kvb::read_layouts(own_image(), kvb::surface_layouts())); }
std::string check_decal_layouts() { return kvb::compare_layouts(kvb::read_layouts(own_image(), kvb::decal_layouts())); }

bool game_has_blob(const kvb::ContentHash& hash) { return kvb::kfc_has_content(to_utf8(to_path(api_path(KILN_PATH_GAME)) / L"enshrouded.kfc"), hash); }

// `vfx_counted`: the game's own VfxResources were counted in its archive (false: the known number stands in for them).
kvb::GameCounts counts_from_game(bool* vfx_counted) {
    *vfx_counted = false;
    const fs::path game = to_path(api_path(KILN_PATH_GAME));
    std::map<uint32_t, kvb::KfcBundle> bundles;
    std::string why;
    if (!kvb::read_kfc_bundles(to_utf8(game / L"enshrouded.kfc"), &bundles, &why)) {
        KV_W("vfx: %s: the budget uses the known numbers for the game's own VFX", why.c_str());
        return {};
    }
    const auto vfx = bundles.find(kvb::kTypeVfx);
    *vfx_counted = vfx != bundles.end() && vfx->second.count != 0;
    return kvb::game_counts_from(bundles);
}

// The VFX resources the game's VFX system holds, as its code says: the count limit VfxSystemCreate reserves its GUID map with
// (sigdb caps/vfx.map_limit_request, client.d/vfx.json). 0: not resolved on this build (a dedicated server, a
// game update); the cook's own number (kvb::Capacity) admits then, as before. Read at the start, before the game runs.
uint32_t capacity_in_code() {
    int64_t v = 0;
    static constexpr char kName[] = "caps/vfx.map_limit_request";
    if (g_api->constant(KilnStr{kName, sizeof kName - 1}, &v) != KILN_OK || v <= 0 || v > (1 << 20)) return 0;
    return static_cast<uint32_t>(v);
}

// The index file, read only up to kvb::kCarryIndexMaxBytes: its size is checked before anything is read, and the read is of that size.
enum class IndexFile { ok, none, too_large, unreadable };
IndexFile read_index_file(const fs::path& file, std::string* out) {
    std::error_code ec;
    if (!fs::exists(file, ec)) return IndexFile::none;
    const auto size = fs::file_size(file, ec);
    if (ec) return IndexFile::unreadable;
    if (size > kvb::kCarryIndexMaxBytes) return IndexFile::too_large;
    std::ifstream f(file, std::ios::binary);
    if (!f) return IndexFile::unreadable;
    out->resize(static_cast<size_t>(size));
    f.read(out->data(), static_cast<std::streamsize>(size));
    out->resize(static_cast<size_t>(f.gcount()));  // a file that shrank meanwhile: what was there (the reader decides)
    return IndexFile::ok;
}

// Atomically, under a name of this process's own (a client and a server sharing a data folder each write whole files; the last one stays,
// and a record either of them reads is checked before it is used).
void write_carry_index(const fs::path& file, const std::string& text) {
    std::error_code ec;
    fs::create_directories(file.parent_path(), ec);
    const fs::path tmp = file.parent_path() / to_path("index." + std::to_string(GetCurrentProcessId()) + ".tmp");
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        f.write(text.data(), static_cast<std::streamsize>(text.size()));
        if (!f) {
            f.close();
            fs::remove(tmp, ec);
            return;
        }
    }
    if (!MoveFileExW(tmp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING)) fs::remove(tmp, ec);
}

// The modules for the binding layout of this build (cook/bindings.json "builds"), else for the newest layout Kiln knows; the late check
// says whether the game's own list is that layout. A layout the modules cannot be placed on keeps the committed modules (the check then
// turns them off).
kvb::ModuleSet modules_for_this_build(const KilnApi* api) {
    kvb::ModuleSet set;
    const kvb::BindingLayouts& layouts = kvb::binding_layouts();
    if (!kvb::binding_layouts_error().empty()) {
        KV_E("vfx: %s: mod particles are off this session (Kiln cannot tell this game's particle bindings)", kvb::binding_layouts_error().c_str());
        return set;
    }
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    std::string exe;
    if (api->build_info(&bi) == KILN_OK && bi.exe_sha256[0]) exe.assign(bi.exe_sha256, strnlen(bi.exe_sha256, sizeof bi.exe_sha256));
    bool listed = false;
    const kvb::BindingLayout* layout = layouts.for_build(exe, &listed);
    std::string why;
    if (!layout || !kvb::module_set_for(layouts, *layout, &set, &why)) {
        KV_E("vfx: Kiln's particle modules cannot be built for this game's binding layout (%s): the committed modules are served", why.c_str());
        return kvb::ModuleSet{};
    }
    // a dedicated server never runs the modules: its line is a debug one
    const char* which = listed ? "this game build's" : "the newest Kiln knows: this game build is not in its list";
    if (api->side() == KILN_SIDE_CLIENT)
        KV_I("vfx: particle modules for binding layout %08x (%s; %zu binding(s) moved)", layout->hash, which, set.moves.size());
    else
        KV_D("vfx: particle modules for binding layout %08x (%s; %zu binding(s) moved)", layout->hash, which, set.moves.size());
    return set;
}

void set_status(const char* state, const std::string& detail, const kvb::CookResult* r) {
    ojson j = r ? kvb::report_json(*r) : ojson::object();
    j["fingerprint"] = state;
    if (!detail.empty()) j["detail"] = detail;
    std::lock_guard lk(g_mu);
    g_status = j.dump();
}

KilnStr as_str(const std::string& s) { return KilnStr{s.data(), s.size()}; }

KilnOwner reskin_owner_locked(const std::string& mod) {
    auto it = g_reskin_owners.find(mod);
    if (it != g_reskin_owners.end()) return it->second;
    const std::string id = "vfx-reskin:" + mod;
    const KilnOwner o = g_api->owner_create(KilnStr{id.data(), id.size()});
    if (o) g_reskin_owners[mod] = o;
    return o;
}

// kiln.assets' put that names the mod a resource is for (its layer takes that mod's place among the others'); null: no such table.
const KilnAssetsVfxApi* assets_for_mod() {
    const auto* vfx = g_api->service ? static_cast<const KilnAssetsVfxApi*>(
        g_api->service(KilnStr{KILN_ASSETS_VFX_SERVICE, sizeof(KILN_ASSETS_VFX_SERVICE) - 1}, 1)) : nullptr;
    return vfx && vfx->header.size >= offsetof(KilnAssetsVfxApi, set_room_request) && vfx->resource_put ? vfx : nullptr;
}

// The first replacement of `guid` in load order that is neither released nor refused is served; the others are not. Under g_mu.
void reskin_reconcile_locked(const kvb::Guid& guid) {
    // Wait for every edit of this key, including standbys, to see the same original.
    for (const Reskin& r : g_reskins)
        if (r.guid == guid && r.waiting) return;
    Reskin* want = nullptr;
    for (Reskin& r : g_reskins)
        if (r.guid == guid && !r.released && !r.failed && !r.skipped && (!want || r.order < want->order)) want = &r;
    KilnAssetKey k{};
    std::memcpy(k.guid, guid.b, 16);
    k.type = kvb::kTypeMaterial;
    for (Reskin& r : g_reskins) {
        if (r.guid != guid || &r == want || !r.served) continue;
        g_assets->resource_remove(r.owner, &k);
        r.served = false;
        KV_I("vfx: %s: material %s no longer replaces %s%s", r.mod.c_str(), r.name.c_str(), kvb::guid_text(guid).c_str(),
             r.released ? " (the mod unloaded): the game draws its own material again from the next start" : "");
    }
    // for its mod: put as Kiln's own it stayed beneath every whole copy of a mod built for the current SDK
    const KilnAssetsVfxApi* vfx = want && !want->served ? assets_for_mod() : nullptr;
    while (want && !want->served) {
        const KilnResult rc = vfx ? vfx->resource_put(want->owner, KilnStr{want->mod.data(), want->mod.size()}, &k, want->data.data(),
                                                      want->data.size(), KILN_ASSET_PUT_OVERRIDE)
                                  : g_assets->resource_put(want->owner, &k, want->data.data(), want->data.size(), KILN_ASSET_PUT_OVERRIDE);
        if (rc == KILN_OK) {
            want->served = true;
            KV_I("vfx: %s: material %s draws in place of the game material %s", want->mod.c_str(), want->name.c_str(), kvb::guid_text(guid).c_str());
            break;
        }
        want->failed = true;
        KV_W("vfx: %s: material %s: kiln.assets refused to replace %s (%d): not a material of this game build? The game's own draws", want->mod.c_str(),
             want->name.c_str(), kvb::guid_text(guid).c_str(), static_cast<int>(rc));
        Reskin* next = nullptr;
        for (Reskin& r : g_reskins)
            if (r.guid == guid && !r.released && !r.failed && !r.skipped && (!next || r.order < next->order)) next = &r;
        want = next;
    }
}

// The boot snapshot holds decoded values only. The game's resource service gives us its bytes
// before the renderer lists textures. No reskin of an edited GUID has been put at this point.
void finish_material_edits(bool ready) {
    std::lock_guard lk(g_mu);
    for (Reskin& first : g_reskins) {
        if (!first.waiting) continue;
        KilnAssetKey key{};
        std::memcpy(key.guid, first.guid.b, 16);
        key.type = kvb::kTypeMaterial;
        Bytes original;
        size_t size = 0;
        if (ready && g_assets->resource_read) try {
            original.resize(64u << 10);  // the largest of 3,526 resources is 2,395 bytes
            if (g_assets->resource_read(&key, original.data(), original.size(), &size) != KILN_OK || size > original.size()) size = 0;
            original.resize(size);
        } catch (...) {
            original.clear();  // a failed read must not hold a whole replacement or the next GUID
        }
        for (Reskin& r : g_reskins) {
            if (r.guid != first.guid || !r.waiting) continue;
            r.waiting = false;
            if (!r.edit) continue;
            std::string warning;
            try {
                if (original.empty()) warning = "cannot read the game's material";
                r.skipped = original.empty() || !kvb::apply_material_edit(original, *r.edit, &r.data, &warning);
            } catch (...) {
                r.skipped = true;
                KV_W("vfx: %s: materials.%s.edits: could not prepare the edit, left out", r.mod.c_str(), r.name.c_str());
                warning.clear();
            }
            r.edit.reset();
            if (!warning.empty())
                KV_W("vfx: %s: materials.%s.edits: %s%s", r.mod.c_str(), r.name.c_str(), warning.c_str(), r.skipped ? ", edit left out" : "");
        }
        reskin_reconcile_locked(first.guid);
    }
}

void KILN_CALL materials_ready(void*) {
    try {
        finish_material_edits(true);
    } catch (...) {
        KV_W("vfx: could not finish the material edits, remaining edits left out");
    }
}

void KILN_CALL reskin_noop(void*) {}

// Once a second on the tick: a watched mod owner that is gone (owner_revoke when the mod unloads) releases its reskins.
void KILN_CALL reskin_tick(const KilnTickInfo*, void*) {
    static uint32_t n = 0;
    if (!g_reskin_watch.load(std::memory_order_acquire) || ++n % 60 != 0) return;
    std::lock_guard lk(g_mu);
    std::set<kvb::Guid> changed;
    std::map<KilnOwner, bool> alive;
    for (Reskin& r : g_reskins) {
        if (!r.watch || r.released) continue;
        auto it = alive.find(r.watch);
        // post() refuses a revoked owner; for a live one it queues a no-op task, the only probe the API offers without an ABI change.
        if (it == alive.end()) it = alive.emplace(r.watch, g_api->post(r.watch, &reskin_noop, nullptr) != KILN_ERR_REVOKED).first;
        if (it->second) continue;
        r.released = true;
        r.watch = 0;
        changed.insert(r.guid);
        KV_I("vfx: %s unloaded: its material %s no longer claims %s", r.mod.c_str(), r.name.c_str(), kvb::guid_text(r.guid).c_str());
    }
    for (const kvb::Guid& g : changed) reskin_reconcile_locked(g);
}

// Kiln.Blocks compiled a material that replaces `guid` for `mod` under the mod's own owner: watch that owner, and serve it again if an
// earlier unload released it (a reload). Under g_mu.
bool reskin_attach_locked(const std::string& mod, const kvb::Guid& guid, KilnOwner owner) {
    if (!owner || g_api->post(owner, &reskin_noop, nullptr) == KILN_ERR_REVOKED) return false;
    for (Reskin& r : g_reskins) {
        if (r.mod != mod || r.guid != guid) continue;
        if (owner && r.watch != owner)
            KV_I("vfx: %s: material %s's replacement of %s now follows the mod's lifetime%s", mod.c_str(), r.name.c_str(), kvb::guid_text(guid).c_str(),
                 r.failed ? " (the game has no such material here: nothing is replaced)" : "");
        r.watch = owner;
        if (r.released) {
            r.released = false;
            r.failed = false;
            KV_I("vfx: %s: material %s replaces %s again (the mod loaded again)", mod.c_str(), r.name.c_str(), kvb::guid_text(guid).c_str());
        }
        reskin_reconcile_locked(guid);
        if (owner) g_reskin_watch.store(true, std::memory_order_release);
        return !r.failed;
    }
    return false;
}

uint32_t reskin_release_locked(const std::string& mod) {
    uint32_t released = 0;
    std::set<kvb::Guid> changed;
    for (Reskin& r : g_reskins) {
        if (r.mod != mod || r.released) continue;
        r.released = true;
        r.watch = 0;
        changed.insert(r.guid);
        ++released;
        KV_I("vfx: %s unloaded: its material %s no longer claims %s", r.mod.c_str(), r.name.c_str(), kvb::guid_text(r.guid).c_str());
    }
    for (const kvb::Guid& g : changed) reskin_reconcile_locked(g);
    return released;
}

// The asset registry (kiln.assets ref_declare, DESIGN 6.1): a mod's VFX block is an asset of its own, <mod>:vfx/<block>, served as
// the VFX resource kiln.vfx registered for it (which lists the block in usedBy). An older kiln.assets: nothing to tell.
void declare_vfx_ref(KilnOwner owner, const std::string& mod, const std::string& block, const kvb::Guid& guid, const char* state) {
    if (!g_assets || g_assets->header.size < offsetof(KilnAssetsApi, ref_remove) + sizeof(void*) || !g_assets->ref_declare || mod.empty())
        return;
    std::string name;
    for (const char c : block) {  // a reference's name is lower case: letters, digits, _ . -
        const char l = c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c;
        name += (l >= 'a' && l <= 'z') || (l >= '0' && l <= '9') || l == '_' || l == '.' || l == '-' ? l : '_';
    }
    const uint8_t* g = guid.b;
    char gt[40];
    std::snprintf(gt, sizeof gt, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4],
                  g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    ojson j = ojson::object();
    j["id"] = mod + ":vfx/" + name;
    j["kind"] = "vfx";
    j["asset"] = mod + ":vfx/" + gt;
    j["mod"] = mod;
    j["label"] = mod + ":" + block;
    j["source"] = "kiln";
    j["state"] = state;
    const std::string text = j.dump();
    if (g_assets->ref_declare(owner ? owner : g_self, KilnStr{text.data(), text.size()}) != KILN_OK)
        KV_D("vfx: %s: the asset registry did not take the reference of %s", mod.c_str(), block.c_str());
}

// Serves the result. false: something can't be served, and then no VFX is registered, since a VFX with a missing blob is fatal.
bool serve(const kvb::CookResult& r, const kiln::boot::Input* boot = nullptr, std::vector<BuildFailure>* failures = nullptr) {
    const KilnAssetsVfxApi* vfx = assets_for_mod();
    const auto* account = g_api->service ? static_cast<const KilnAssetsInternalApi*>(
        g_api->service(KilnStr{KILN_ASSETS_INTERNAL_SERVICE, sizeof(KILN_ASSETS_INTERNAL_SERVICE) - 1}, KILN_ASSETS_INTERNAL_VERSION)) : nullptr;
    const bool by_mod = account && account->header.size >= offsetof(KilnAssetsInternalApi, blob_for) + sizeof(void*) && account->blob_for;
    for (const kvb::ServedBlob& b : r.blobs) {
        KilnContentHash h{b.hash.size, b.hash.h0, b.hash.h1, b.hash.h2};
        const KilnResult rc = g_assets->blob_override(g_self, &h, b.data.data(), b.data.size());
        if (rc != KILN_OK) {
            KV_E("vfx: blob %s (%s): kiln.assets refused it (%d): no Kiln VFX this session", b.what.c_str(), kvb::content_hash_text(b.hash).c_str(), static_cast<int>(rc));
            return false;
        }
        if (by_mod && !b.mod.empty()) account->blob_for(g_self, KilnStr{b.mod.data(), b.mod.size()}, &h);  // whose file it is, for the memory line
        // Read it back: the game reads through this same map. A shader blob it can't find or that doesn't hash right would be fatal.
        Bytes back(b.data.size());
        size_t got = 0;
        if (g_assets->blob_read(&h, back.data(), back.size(), &got) != KILN_OK || got != b.data.size() || kvb::content_hash(back.data(), got) != b.hash) {
            KV_E("vfx: blob %s: what kiln.assets serves is not what was built: no Kiln VFX this session", b.what.c_str());
            return false;
        }
    }
    std::set<kvb::Guid> edited;
    for (const kvb::ServedResource& s : r.resources)
        if (s.edit) edited.insert(s.guid);
    for (const kvb::ServedResource& s : r.resources) {
        if (s.type == kvb::kTypeVfx) continue;
        KilnAssetKey k{};
        std::memcpy(k.guid, s.guid.b, 16);
        k.type = s.type;
        // A game material's replacement belongs to its mod, never to kiln.vfx: it goes away when the mod unloads (reskin_tick).
        if (s.override) {
            if (s.mod.empty()) continue;
            std::lock_guard lk(g_mu);
            Reskin r;
            r.mod = s.mod;
            const std::string prefix = s.mod + " material ";
            r.name = s.what.rfind(prefix, 0) == 0 ? s.what.substr(prefix.size()) : s.what;
            r.guid = s.guid;
            r.data = s.data;
            r.edit = s.edit;
            r.skipped = r.edit.has_value();  // unsafe to serve until we have the original
            r.waiting = edited.count(s.guid) != 0;
            r.order = g_reskins.size();  // the cook lists them in load order
            r.owner = reskin_owner_locked(s.mod);
            if (!r.owner) {
                KV_W("vfx: %s: cannot allocate a reskin owner: the game's material draws", s.mod.c_str());
                if (boot && boot->strict(s.mod)) return false;
                continue;
            }
            g_reskins.push_back(std::move(r));
            if (!g_reskins.back().waiting) reskin_reconcile_locked(s.guid);
            if (boot && boot->strict(s.mod) && g_reskins.back().failed) return false;
            continue;
        }
        const KilnResult rc = g_assets->resource_put(g_self, &k, s.data.data(), s.data.size(), KILN_ASSET_PUT_NEW);
        if (rc != KILN_OK) {
            KV_E("vfx: %s: kiln.assets refused it (%d): no Kiln VFX this session", s.what.c_str(), static_cast<int>(rc));
            return false;
        }
    }
    // The callback may run immediately. Do not hold g_mu across registration.
    if (!edited.empty() && (g_assets->header.size < offsetof(KilnAssetsApi, when_resources_ready) + sizeof(void*) ||
                            !g_assets->when_resources_ready || g_assets->when_resources_ready(&materials_ready, nullptr) != KILN_OK))
        finish_material_edits(false);
    for (const kvb::ServedResource& s : r.resources) {
        if (s.type != kvb::kTypeVfx) continue;
        KilnAssetKey k{};
        std::memcpy(k.guid, s.guid.b, 16);
        k.type = s.type;
        const KilnResult rc = vfx
            ? vfx->resource_put(g_self, KilnStr{s.mod.data(), s.mod.size()}, &k, s.data.data(), s.data.size(), KILN_ASSET_PUT_NEW)
            : g_assets->resource_put(g_self, &k, s.data.data(), s.data.size(), KILN_ASSET_PUT_NEW);
        if (rc != KILN_OK) {
            KV_E("vfx: %s: kiln.assets refused it (%d): this VFX is not registered", s.what.c_str(), static_cast<int>(rc));
            if (failures && !s.mod.empty())
                failures->push_back({s.mod, "vfx", s.what, "kiln.assets refused the VFX resource " + s.what + "; see kiln.log"});
            if (boot) return false;  // ordinary on_ready keeps its per-VFX fallback
            continue;
        }
        kvx::mp::served(s.mod, s.what, s.guid, s.data);
        if (!s.mod.empty() && s.what.rfind(s.mod + ":", 0) == 0)
            declare_vfx_ref(g_self, s.mod, s.what.substr(s.mod.size() + 1), s.guid, "registered");
    }
    return true;
}

}  // namespace

// The first required participant of a boot generation whose own blocks or OnBoot documents hold a "vfx" (vfx) or "materials"
// (materials) section: {mod, file}, or empty. A Refusal of read_mod (a file of its left out) goes up as it is.
std::pair<std::string, std::string> required_vfx_content(const KilnApi* api, const kiln::boot::Input& boot, bool vfx, bool materials) {
    if (!g_api) g_api = api;
    if (boot.required.empty()) return {};
    const fs::path pending = to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"pending";
    kvx_pending::Budget pending_budget;
    for (const std::string& dir : mod_folders()) {
        kvb::ModInput m;
        if (!read_mod(dir, pending, &m, &boot, nullptr, &pending_budget) || !boot.strict(m.id)) continue;
        for (const auto& [file, text] : m.documents) {
            if (file.rfind("pending/", 0) == 0) continue;  // Kiln's own cache of its code
            const ojson doc = kvb::parse_relaxed(text);
            if (!doc.is_object()) continue;
            for (const auto& [key, want] : {std::pair{"vfx", vfx}, std::pair{"materials", materials}})
                if (want && doc.contains(key) && doc[key].is_object() && !doc[key].empty()) return {m.id, file};
        }
    }
    return {};
}

namespace {
// ---- the resource budget (package 17a S2; ledger.h) ----------------------------------------------------------------------------

// The capability rows of the appended members. vfx.budget: the game's table can be read on this build; blocks.vfx_registration:
// also its resources' bytes can be compared and Kiln's VFX are built this session (`off` empty). Reported with the table, before
// the mods load (chapter 17 I1: a table not read yet is the answers' readiness, not a missing capability), and again when the
// start's build or the guard turns them off.
struct Row {
    std::string off;  // why it is off; empty: on
    uint32_t reason = KILN_CAP_REASON_NONE;
};
Row g_budget_row{"kiln.vfx has not started", KILN_CAP_REASON_SERVICE_MISSING}, g_registration_row{"kiln.vfx has not started", KILN_CAP_REASON_SERVICE_MISSING};
std::mutex g_rows_mu;  // the two rows
bool g_rows_started = false;

void report_row(const char* name, const Row& row, const char* on = nullptr) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    static constexpr char kOn[] = "kiln.vfx v1, 0.2.0-dev.29";
    const std::string text = row.off.empty() ? std::string(on ? on : kOn) : row.off;
    caps->report(g_self, KilnStr{name, std::strlen(name)}, row.off.empty() ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 row.off.empty() ? KILN_CAP_REASON_NONE : row.reason, KilnStr{text.data(), text.size()});
}

// vfx.decals (sigdb/capabilities/vfx.json): no registration, no decals; else on unless this start leaves decals out.
void report_decals_row() {
    Row r;
    {
        std::lock_guard lk(g_rows_mu);
        if (!g_rows_started) return;
        r = g_registration_row;
    }
    std::string grass_off;
    if (r.off.empty()) {
        std::lock_guard lk(g_mu);
        if (!g_skip_decals.empty()) r = {"kiln.vfx decals are off: " + g_skip_decals, g_skip_decals_reason};
        else grass_off = g_modules.grass_off;
    }
    std::string on;
    if (g_api->side() == KILN_SIDE_CLIENT) {
        on = grass_off.empty()
                 ? "kiln.vfx decals (surfaces, following entities and grass flattening)"
                 : "kiln.vfx decals (surfaces and following entities; grass flattening is off: " + grass_off + ")";
    } else {
        on = "kiln.vfx decals: a dedicated server builds no effects and relays decal plays to Kiln clients, which build and draw them";
    }
    report_row("vfx.decals", r, on.c_str());
}

// Lowers a row that is on (the first reason stays) and reports both; the members follow (ledger::set_available).
void lower_rows(bool budget, bool registration, const std::string& why, uint32_t reason) {
    Row b, r;
    {
        std::lock_guard lk(g_rows_mu);
        if (!g_rows_started) return;
        bool changed = false;
        if (budget && g_budget_row.off.empty()) g_budget_row = {why, reason}, changed = true;
        if ((budget || registration) && g_registration_row.off.empty()) g_registration_row = {why, reason}, changed = true;
        if (!changed) return;
        b = g_budget_row, r = g_registration_row;
    }
    ledger::set_available(b.off.empty(), r.off.empty());
    KV_W("vfx: %s%s off: %s", budget ? "vfx.budget and " : "", "blocks.vfx_registration", why.c_str());
    report_row("vfx.budget", b);
    report_row("blocks.vfx_registration", r);
    report_decals_row();
}

void rows_after_build(const std::string& off) {
    if (!off.empty()) lower_rows(false, true, off, KILN_CAP_REASON_FAULTED);
}

// What became, at this start, of each definition a mod stored at an earlier one (a pending file with a "registration"): the
// receipt is that definition's only when its id derives from this file's block (a file edited by hand is not it).
std::vector<ledger::Stored> stored_receipts(const std::vector<kvb::ModInput>& mods, const kvb::CookResult& r) {
    std::vector<ledger::Stored> out;
    for (const kvb::ModInput& m : mods)
        for (const auto& [file, text] : m.documents) {
            if (file.rfind("pending/", 0) != 0) continue;
            const ojson doc = kvb::parse_relaxed(text);
            if (!doc.is_object() || !doc.contains("registration") || !doc["registration"].is_string() || !doc.contains("vfx") ||
                !doc["vfx"].is_object() || doc["vfx"].size() != 1 || !doc["vfx"].begin().value().is_object())
                continue;
            ledger::Stored st;
            if (!ledger::uuid_parse(doc["registration"].get<std::string>(), &st.registration)) continue;
            st.mod = m.id;
            st.name = doc["vfx"].begin().key();
            const ojson& block = doc["vfx"].begin().value();
            const std::string id_name = block.contains("was") && block["was"].is_string() ? block["was"].get<std::string>() : st.name;
            const kvb::Guid guid = kvb::block_id(m.id, "vfx", id_name);
            std::memcpy(st.guid.data(), guid.b, 16);
            if (ledger::registration_id(m.id, st.guid, nlohmann::json::parse(block.dump()).dump()) != st.registration) continue;
            const std::string written = block.dump();
            st.definition = bytes_hash(reinterpret_cast<const uint8_t*>(written.data()), written.size());  // as the builder hashes a block
            const auto built = std::find_if(r.blocks.begin(), r.blocks.end(), [&](const kvb::BuiltBlock& b) { return b.mod == m.id && b.name == st.name; });
            if (built != r.blocks.end() && built->guid == guid && built->definition == st.definition) {
                st.built = true;
            } else if (built != r.blocks.end()) {
                st.code = KILN_DEFINE_SUPERSEDED;
                st.why = "the mod's own block " + st.name + " (a data file or a baked one comes first) is what this start built";
            } else {
                st.code = KILN_DEFINE_GAME_REFUSED;
                st.why = "this start did not build it (kiln.log says why)";
                if (const auto e = r.mod_errors.find(m.id); e != r.mod_errors.end()) {
                    for (const std::string& line : e->second) {
                        if (line.find("over the game's limits") != std::string::npos) {
                            st.code = KILN_DEFINE_CAPACITY_EXCEEDED, st.why = line;
                            break;
                        }
                        if (line.find("vfx." + st.name) != std::string::npos) st.why = line;
                    }
                }
            }
            out.push_back(std::move(st));
        }
    return out;
}

ledger::Id id_of(const kvb::Guid& g) {
    ledger::Id id{};
    std::memcpy(id.data(), g.b, 16);
    return id;
}

// ---- room for more (expand_runtime.h) ----

// The effects the mods' documents define, their own files' and the ones stored from code. Counted by id (the block's "was",
// else its name), as the cook takes them: a block that a mod has in a data file and stored from code is one effect in one place.
// A block refused later only makes the count a little high.
uint32_t vfx_blocks(const std::vector<kvb::ModInput>& mods) {
    uint32_t n = 0;
    for (const kvb::ModInput& m : mods) {
        std::set<kvb::Guid> ids;
        for (const auto& [file, text] : m.documents) {
            const ojson doc = kvb::parse_relaxed(text);
            if (!doc.is_object() || !doc.contains("vfx") || !doc["vfx"].is_object()) continue;
            for (auto it = doc["vfx"].begin(); it != doc["vfx"].end(); ++it) {
                const ojson& block = it.value();
                const bool was = block.is_object() && block.contains("was") && block["was"].is_string();
                ids.insert(kvb::block_id(m.id, "vfx", was ? block["was"].get<std::string>() : it.key()));
            }
        }
        n += static_cast<uint32_t>(ids.size());
    }
    return n;
}

// More effects than the stock table holds: the larger one is written before the cook admits against it, and kiln.assets'
// budget is asked again. `b`: what the budget said so far. `archive_vfx`: the VFX in the archive the game loads, which another
// loader may have added to; they take room beside the game's own, which is all the budget counts before the game runs.
void ask_room(const std::vector<kvb::ModInput>& mods, uint32_t archive_vfx, const KilnAssetsVfxApi* assets, KilnOwner self,
              ledger::Boot* b) {
    const uint32_t need = std::max(b->game_vfx, archive_vfx) + b->reserved + vfx_blocks(mods);
    if (need <= b->admission || !assets || !assets->set_capacity) return;
    const uint32_t room = expansion::room_for(need);
    if (room <= b->admission || assets->set_capacity(self, room) != KILN_OK) return;
    KilnAssetsVfxBudget now{};
    now.size = sizeof now;
    if (assets->budget(&now) == KILN_OK && now.capacity == room && now.game <= now.capacity && now.reserved <= now.capacity - now.game)
        b->admission = now.capacity, b->reserved = now.reserved;
}

}  // namespace

void build_on_ready(const KilnApi* api, KilnOwner self, const kiln::boot::Input* boot, std::vector<BuildFailure>* failures) {
    g_api = api;
    g_self = self;
    // a boot generation: a required participant whose VFX or materials this start cannot build at all is refused (kiln.boot stops the
    // start); another mod's are off with the lines below, as they always were
    const auto refuse_required = [&](bool vfx, bool materials, const std::string& why) {
        if (!boot) {
            // The on_ready file build (no boot input yet): every mod's file with such a section is noted, as required_vfx_content finds
            // them; the collector's prepare refuses the ones of a required participant (held.h).
            if (failures) {
                const fs::path pending = to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"pending";
                kvx_pending::Budget pending_budget;
                for (const auto& dir : mod_folders()) {
                    kvb::ModInput m;
                    if (!read_mod(dir, pending, &m, nullptr, nullptr, &pending_budget)) continue;
                    for (const auto& [file, text] : m.documents) {
                        if (file.rfind("pending/", 0) == 0) continue;  // Kiln's own cache of its code
                        const ojson doc = kvb::parse_relaxed(text);
                        if (!doc.is_object()) continue;
                        for (const auto& [key, want] : {std::pair{"vfx", vfx}, std::pair{"materials", materials}})
                            if (want && doc.contains(key) && doc[key].is_object() && !doc[key].empty()) {
                                failures->push_back({m.id, "vfx", file, "kiln.vfx: " + file + ": " + why});
                                break;
                            }
                    }
                }
            }
            return;
        }
        std::pair<std::string, std::string> hit;
        try {
            hit = required_vfx_content(api, *boot, vfx, materials);
        } catch (const kiln::boot::Refusal&) {
            throw;
        } catch (const std::exception&) {
            return;  // what cannot even be read is said by the lines of the build
        }
        if (!hit.first.empty())
            throw kiln::boot::Refusal(hit.first, "vfx", hit.second, "kiln.vfx: " + hit.second + ": its " + (vfx && materials ? "VFX and materials" : vfx ? "VFX" : "materials") +
                                                                       " cannot be built in this start: " + why);
    };
    // The resource budget's view of this start (ledger.h): what was built and served, what each definition stored at an
    // earlier start became. Published on every way out of this function, also when nothing was built (`off` says why
    // Kiln's VFX are not built at all this session: then blocks.vfx_registration is off).
    struct LedgerBoot {
        ledger::Boot b;
        std::string off;
        bool served = false;  // this start's VFX were served (else none of them is registered)
        ~LedgerBoot() {
            try {
                if (!served) {
                    b.built.clear();
                    for (ledger::Stored& st : b.stored)
                        if (st.built)
                            st.built = false, st.code = KILN_DEFINE_GAME_REFUSED,
                            st.why = off.empty() ? "kiln.assets refused part of this start's VFX: none of them is registered" : off;
                }
                ledger::boot(std::move(b));
                rows_after_build(off);
            } catch (...) {
            }
        }
    } lb;
    {
        const std::string data = api_path(KILN_PATH_DATA);
        ledger::set_pending_root(data.empty() ? fs::path() : to_path(data) / L"vfx" / L"pending");
        const uint32_t in_code = capacity_in_code();
        lb.b.admission = in_code ? in_code : kvb::Capacity{}.vfx;
        if (!in_code) KV_I("vfx: the game's VFX count limit is not known from its code on this build: the build admits against %u", lb.b.admission);
    }
    try {
        g_assets = static_cast<const KilnAssetsApi*>(api->service(KilnStr{KILN_ASSETS_SERVICE, sizeof(KILN_ASSETS_SERVICE) - 1}, 1));
        if (!g_assets || g_assets->header.size < sizeof(KilnAssetsApi)) {
            KV_W("vfx: kiln.assets is not there: no Kiln VFX this session");
            set_status("not checked", "no kiln.assets", nullptr);
            lb.off = "kiln.assets is not there: no Kiln VFX this session";
            refuse_required(true, true, "kiln.assets is not there, so no Kiln VFX or material is built");
            kvx::surface::publish({}, 0, 0, KILN_CAP_REASON_FAULTED, "kiln.assets is not there: no Kiln material is built this start");
            return;
        }
        const std::string diff = check_layouts();
        if (!diff.empty()) {
            KV_E("vfx: this game build changed what Kiln's particle modules were made for: mod particles are off until Kiln is updated; game VFX still "
                 "work. %s",
                 diff.c_str());
        }
        const std::string material_diff = check_material_layouts();
        if (!material_diff.empty()) {
            KV_E("vfx: this game build changed what Kiln's materials are written for: new materials are off until Kiln is updated, and models that name one "
                 "don't draw; the game's own materials still work. %s",
                 material_diff.c_str());
        }
        if (!diff.empty()) lb.off = "this game build changed what Kiln's particle modules are written for: mod VFX are off until Kiln is updated";
        if (!diff.empty() && !material_diff.empty()) {
            set_status("changed", diff + "; " + material_diff, nullptr);
            refuse_required(true, true, "this game build changed what Kiln's particle modules and materials are written for (kiln.log says what)");
            kvx::surface::publish({}, 0, 0, KILN_CAP_REASON_FAULTED,
                                  "this game build changed what Kiln's materials are written for: transparent materials are off until Kiln is updated");
            return;
        }
        if (!diff.empty()) refuse_required(true, false, "this game build changed what Kiln's particle modules are written for (kiln.log says what)");
        if (!material_diff.empty()) refuse_required(false, true, "this game build changed what Kiln's materials are written for (kiln.log says what)");
        g_game = counts_from_game(&lb.b.game_counted);
        const uint32_t archive_vfx = g_game.vfx;
        std::string vfx_admission_error;
        // In an ordinary start the assets manifests have been read by now. In a boot generation
        // their collector may register more afterward. The asset store enforces the same limit
        // at each resource_put, including calls made after this snapshot.
        if (api->side() == KILN_SIDE_CLIENT && core_game() && !core_game()->is_sim()) {
            const auto* budget_api = static_cast<const KilnAssetsVfxApi*>(
                api->service(KilnStr{KILN_ASSETS_VFX_SERVICE, sizeof(KILN_ASSETS_VFX_SERVICE) - 1}, 1));
            KilnAssetsVfxBudget budget{};
            budget.size = sizeof budget;
            if (!budget_api || budget_api->header.size < offsetof(KilnAssetsVfxApi, set_room_request) || !budget_api->budget ||
                budget_api->budget(&budget) != KILN_OK || !budget.capacity ||
                budget.game > budget.capacity || budget.reserved > budget.capacity - budget.game) {
                vfx_admission_error = "the shared VFX resource count is unavailable; new VFX cannot be admitted";
                lb.off = vfx_admission_error;
                KV_W("vfx: %s", vfx_admission_error.c_str());
                refuse_required(true, false, vfx_admission_error);
            } else {
                g_game.vfx = budget.game;
                lb.b.game_counted = true;
                lb.b.reserved = budget.reserved;
                lb.b.admission = budget.capacity;
            }
        }
        lb.b.game_vfx = g_game.vfx;
        if (!kvb::read_game_materials(to_utf8(to_path(api_path(KILN_PATH_GAME)) / L"enshrouded.kfc"), &g_game_materials))
            KV_W("vfx: original material keys could not be read: material replacements are refused this session");

        const std::vector<std::string> skip = skip_list();
        const fs::path pending = to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"pending";
        std::vector<kvb::ModInput> mods;
        kvx_pending::Budget pending_budget;
        pending_budget.skipped = skip;
        for (const std::string& dir : mod_folders()) {
            kvb::ModInput m;
            if (!read_mod(dir, pending, &m, boot, failures, &pending_budget)) continue;
            if (std::find(skip.begin(), skip.end(), m.id) != skip.end()) {
                KV_I("vfx: %s: skipped by kiln/config/vfx.json", m.id.c_str());
                continue;
            }
            mods.push_back(std::move(m));
        }
        expansion::note_game(lb.b.game_vfx);
        if (diff.empty() && vfx_admission_error.empty() && api->side() == KILN_SIDE_CLIENT && core_game() && !core_game()->is_sim())
            ask_room(mods, archive_vfx,
                     static_cast<const KilnAssetsVfxApi*>(api->service(KilnStr{KILN_ASSETS_VFX_SERVICE, sizeof(KILN_ASSETS_VFX_SERVICE) - 1}, 1)),
                     self, &lb.b);
        lb.b.growable = expansion::growable();
        kvb::CookOptions opt;
        opt.game = g_game;
        opt.game.vfx += lb.b.reserved;
        opt.capacity.vfx = lb.b.admission;  // the game's own count limit where its code says it (the budget reads the live one)
        opt.game_has_material = [](const kvb::Guid& g) { return g_game_materials.count(g) != 0; };
        opt.read_file = &read_all;
        opt.cache = disk_cache();
        opt.game_has_blob = game_has_blob;
        opt.skip_vfx = !diff.empty() || !vfx_admission_error.empty();
        opt.skip_materials = !material_diff.empty();
        // Transparent surfaces have their own gate: a change in what their route is written for turns off those alone (Pbr materials and VFX stay on).
        if (const std::string surface_diff = check_surface_layouts(); !surface_diff.empty()) {
            KV_E("vfx: this game build changed what Kiln's transparent materials are written for: they are off until Kiln is updated, and models that name "
                 "one don't draw; other materials still work. %s",
                 surface_diff.c_str());
            opt.skip_surfaces = "this game build changed what they are written for: " + surface_diff;
        }
        {
            std::lock_guard lk(g_mu);
            g_skip_surfaces = opt.skip_surfaces;
        }
        // Ground decals have their own gate too.
        if (const std::string decal_diff = check_decal_layouts(); !decal_diff.empty()) {
            KV_E("vfx: this game build changed what Kiln's ground decals are written for: they are off until Kiln is updated; the rest of each effect "
                 "still plays. %s",
                 decal_diff.c_str());
            opt.skip_decals = "this game build changed what they are written for: " + decal_diff;
        }
        shader_switches(&opt);
        const kvb::ModuleSet modules = modules_for_this_build(api);
        {
            std::lock_guard lk(g_mu);
            g_modules = modules;
        }
        opt.modules = &modules;
        if (opt.skip_decals.empty()) opt.skip_decals = modules.decals_off;
        {
            std::lock_guard lk(g_mu);
            g_skip_decals = opt.skip_decals;
            g_skip_decals_reason = opt.skip_decals.rfind("kiln/config/vfx.json", 0) == 0 ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_FAULTED;
        }
        report_decals_row();
        // model particles (api-appearance D): the models an earlier session learned, or the mods' own files name (model_particle.cpp)
        kvx::mp::load(api, self, [excluded = boot ? boot->excluded : std::set<std::string>{}] { return installed_models(excluded); });
        if (api->side() == KILN_SIDE_CLIENT) opt.model_of = &kvx::mp::model_of;  // a dedicated server draws no model: no lookup, no warning
        const char* fingerprint = diff.empty() && material_diff.empty() ? "ok" : "changed";
        const std::string fingerprint_detail = diff.empty() ? material_diff : diff;
        // This runs in on_ready, before the game's window: a long build says where it is, so that it is not taken for a hang. kiln.log gets a
        // line at the start and about every 5 s; progress.json's detail (kiln-core's step "plugins", which the launcher shows) each
        // call (kiln.progress v2; nothing with an older core, and kiln-core writes it at most every 250 ms).
        const auto* progress = static_cast<const KilnProgressApi*>(api->service(KilnStr{KILN_PROGRESS_SERVICE, sizeof(KILN_PROGRESS_SERVICE) - 1}, 1));
        if (progress && (progress->header.size < offsetof(KilnProgressApi, step) + sizeof(void*) || !progress->step)) progress = nullptr;
        opt.progress = [progress, logged = uint64_t{0}](const std::string& mod, size_t nth, size_t of, const char* kind, const std::string& name,
                                                        size_t done, size_t total) mutable {
            try {  // a progress line is worth nothing next to the build: out of memory here costs the line only
                const bool vfx = std::string_view(kind) == "VFX";
                const uint64_t now = GetTickCount64();
                if (!logged || now - logged >= 5000) {
                    logged = now;
                    if (vfx) KV_I("vfx: %s: VFX %zu of %zu", mod.c_str(), done + 1, total);
                    else KV_I("vfx: materials %zu of %zu", done, total);
                }
                if (!progress) return;
                const std::string which = of > 1 ? " (mod " + std::to_string(nth) + " of " + std::to_string(of) + ")" : "";
                const std::string detail = vfx ? "kiln-vfx: building the VFX of " + mod + which + ": " + name + " (" + std::to_string(done + 1) + " of " + std::to_string(total) + ")"
                                               : "kiln-vfx: preparing your mods' materials, " + std::to_string(done) + " of " + std::to_string(total);
                progress->step(KilnStr{"plugins", 7}, KilnStr{nullptr, 0}, KilnStr{detail.data(), detail.size()}, 0, 0);
            } catch (...) {
            }
        };
        std::vector<kvb::MaterialRecord> records;
        bool records_whole = true;  // a record lost (out of memory): the index is not rewritten from this start
        opt.record_files = &g_file_records;
        opt.record_material = [&records, &records_whole](const kvb::MaterialRecord& rec) {
            try {
                records.push_back(rec);
            } catch (...) {
                records_whole = false;
            }
        };
        // The carry-over index of the last starts (kvb::MaterialRecord, carry.cpp): a material whose definition and files did not change
        // takes its maps from the texture cache without decoding a texture, also in the first start after a Kiln update. Only beside a
        // texture cache. The index is a hint: whatever goes wrong in reading, parsing, using or writing it costs the index and nothing else
        // (never this function's catch below, which would give up every material and VFX).
        std::vector<kvb::MaterialRecord> carried;
        std::map<std::pair<std::string, std::string>, size_t> carried_at;
        fs::path index_file;
        bool use_index = false;
        try {
            index_file = to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"cache" / L"index.json";
            use_index = static_cast<bool>(opt.cache.get);
            std::string text, why;
            if (use_index) {
                switch (read_index_file(index_file, &text)) {
                    case IndexFile::none:
                        KV_D("vfx: no carry-over index yet (%s): every material is built from its textures", to_utf8(index_file).c_str());
                        break;
                    case IndexFile::too_large:
                        KV_I("vfx: the carry-over index is not used (larger than %zu MiB): every material is built from its textures, and the index is written again",
                             kvb::kCarryIndexMaxBytes >> 20);
                        break;
                    case IndexFile::unreadable:
                        KV_I("vfx: the carry-over index is not used (it cannot be read): every material is built from its textures, and the index is written again");
                        break;
                    case IndexFile::ok:
                        if (!kvb::read_carry_index(text, &carried, &why)) {
                            KV_I("vfx: the carry-over index is not used (%s): every material is built from its textures, and the index is written again", why.c_str());
                        } else {
                            for (size_t i = 0; i < carried.size(); ++i) carried_at[{carried[i].mod, carried[i].name}] = i;
                            opt.carried_material = [&carried, &carried_at](const std::string& mod, const std::string& name,
                                                                            const std::string& def) -> const kvb::MaterialRecord* {
                                const auto it = carried_at.find({mod, name});
                                return it != carried_at.end() && carried[it->second].definition_text == def ? &carried[it->second] : nullptr;
                            };
                        }
                        break;
                }
            }
        } catch (...) {
            carried.clear();
            carried_at.clear();
            opt.carried_material = nullptr;
            KV_I("vfx: the carry-over index is not used (it could not be read): every material is built from its textures");
        }
        const uint64_t t0 = GetTickCount64();
        const kvb::CookResult r = kvb::cook_mods(mods, opt);
        // a required participant whose VFX or materials did not all build is refused before anything is served (the prepare's
        // catch takes back what this build did); another mod's errors are logged below as they always were
        record_cook_failures(failures, r.mod_errors);
        if (boot)
            for (const auto& [id, errs] : r.mod_errors)
                if (!errs.empty() && boot->strict(id)) {
                    const std::string& e = errs.front();
                    const size_t a = e.find(": "), b = a == std::string::npos ? a : e.find(": ", a + 2);  // "<mod>: <file>: ..."
                    const std::string key = b == std::string::npos ? std::string() : e.substr(a + 2, b - a - 2);
                    throw kiln::boot::Refusal(id, "vfx", key.find('/') != std::string::npos ? key : std::string(),
                                              "kiln.vfx: " + e + (errs.size() > 1 ? " (and " + std::to_string(errs.size() - 1) + " more, kiln.log)" : ""));
                }
        if (r.materials_carried || r.materials_built) {
            KV_I("vfx: %u material(s) taken as the last start built them, %u built from their textures, in %llu ms", r.materials_carried, r.materials_built,
                 static_cast<unsigned long long>(GetTickCount64() - t0));
            if (opt.carried_material)
                for (const std::string& n : r.carry_notes) KV_D("vfx: built again: %s", n.c_str());
        }
        if (use_index && records_whole) {
            try {
                write_carry_index(index_file, kvb::carry_index_json(kvb::carry_merge(records, carried)));
            } catch (...) {
                KV_W("vfx: the carry-over index could not be written: the next start builds every material from its textures");
            }
        }
        {
            std::lock_guard lk(g_mu);
            for (kvb::MaterialRecord& rec : records) {
                const auto key = std::make_pair(rec.mod, rec.name);
                g_material_records[key] = std::move(rec);
            }
        }
        lb.b.stored = stored_receipts(mods, r);
        for (const std::string& e : r.errors) KV_E("vfx: %s", e.c_str());
        for (const std::string& e : r.refused_mods) KV_E("vfx: %s", e.c_str());
        for (const std::string& w : r.warnings) KV_W("vfx: %s", w.c_str());
        for (const std::string& n : r.notes) KV_I("vfx: %s", n.c_str());  // once, here: Kiln.Blocks' define reads only the warnings
        if (r.blocks.empty() && r.materials.empty()) {
            kvx::surface::publish_build(r, opt);  // no transparent material: the row says so
            set_status(fingerprint, fingerprint_detail, &r);
            if (r.mods_with_vfx) KV_W("vfx: no Kiln VFX or materials built from %u mod(s) with such blocks", r.mods_with_vfx);
            return;
        }
        if (!serve(r, boot, failures)) {
            build_forget();
            set_status(fingerprint, "kiln.assets refused a part: nothing registered", &r);
            refuse_required(true, true, "kiln.assets refused part of the built VFX or materials");
            kvx::surface::publish({}, 0, 0, KILN_CAP_REASON_FAULTED, "kiln.assets refused part of the built materials: none is registered this start");
            return;
        }
        {
            std::lock_guard lk(g_mu);
            if (!g_reskins.empty() && !g_reskin_tick) {
                if (api->subscribe_tick(self, KILN_TICK_POST, &reskin_tick, nullptr, &g_reskin_tick) != KILN_OK)
                    KV_W("vfx: no tick: a reskin stays until the next start even if its mod unloads");
            }
        }
        {
            std::lock_guard lk(g_mu);
            for (const kvb::BuiltBlock& b : r.blocks) {
                g_built[b.guid] = Built{b.definition, !b.loops, b.length, b.mod + ":" + b.name};
                g_built[b.guid].decals = b.decals != 0;
                g_built[b.guid].grass = b.flattens;
            }
            g_subsurface_count = subsurface::served_count(r.materials, g_reskins);
            for (const kvb::BuiltMaterialBlock& m : r.materials) {
                // Replacements share the game material's GUID across mods: they are known by mod and GUID.
                if (m.replaces) g_reskin_defs[{m.mod, m.guid}] = m.definition;
                else g_built[m.guid] = Built{m.definition, false, {}, m.mod + ":" + m.name};
                if (m.effect == kvb::kEffectGrid) {
                    g_surface_tags[{m.mod, m.name}] = SurfaceServed{m.definition, m.tag, m.hook && !r.surface_module.empty(), m.hook_hash};
                    g_next_surface_tag = std::max(g_next_surface_tag, m.tag + 1);
                }
            }
            for (const kvb::ServedResource& s : r.resources)
                if (s.type == kvb::kTypeVfx)
                    if (auto it = g_built.find(s.guid); it != g_built.end()) {
                        it->second.served = bytes_hash(s.data.data(), s.data.size());
                        it->second.served_size = static_cast<uint32_t>(s.data.size());
                    }
        }
        lb.served = true;
        kvx::surface::publish_build(r, opt);  // kiln.ui grafts it into the game's Grid shader
        texpool::set_mods(r.effect_textures);  // the game makes its texture pool after this
        datastore::set_mods(r.effect_data);    // and its effect data store after that
        for (const kvb::BuiltBlock& b : r.blocks) {
            ledger::BuiltVfx v;
            std::memcpy(v.guid.data(), b.guid.b, 16);
            v.mod = b.mod, v.name = b.name, v.definition = b.definition;
            lb.b.built.push_back(std::move(v));
        }
        if (!r.blocks.empty()) g_own_checks.store(600);
        set_status(fingerprint, fingerprint_detail, &r);
        const kvb::Capacity& cap = r.capacity;
        if (r.used_decals) KV_I("vfx: built %u ground decal(s): decal materials %u+%u of %u", r.used_decals, g_game.decals, r.used_decals, cap.decals);
        if (!r.materials.empty()) {
            const auto replacing = static_cast<unsigned>(std::count_if(r.materials.begin(), r.materials.end(), [](const kvb::BuiltMaterialBlock& m) { return m.replaces; }));
            KV_I("vfx: built %u Kiln material(s): Pbr %u+%u of %u, Grid %u (shared pool of %u), streamed textures %u+%u of %u",
                 static_cast<unsigned>(r.materials.size()), g_game.materials, r.used_materials, cap.materials, r.used_grid_materials, cap.grid_materials,
                 g_game.streamed_textures, r.used_streamed_textures, cap.streamed_textures);
            if (replacing) KV_I("vfx: %u material(s) of mods draw in place of the game's own (\"replaces\")", replacing);
            if (!r.surface_module.empty())
                KV_I("vfx: verified and linked shaders for %u transparent material(s) (%u distinct, %llu bytes). "
                     "See vfx.surface_transparent for Grid pipeline availability",
                     r.surface.cases, r.surface.hooks, static_cast<unsigned long long>(r.surface_module.size()));
        }
        if (r.blocks.empty()) return;
        kvx::mp::start(api, self);  // learns the models the served blocks named, for the next start
        kvx::mp::check_served(api, self, [](const kvb::Guid& vfx, const Bytes& data) {  // an effect without a model nobody has
            std::lock_guard lk(g_mu);
            if (const auto it = g_built.find(vfx); it != g_built.end())
                it->second.served = bytes_hash(data.data(), data.size()), it->second.served_size = static_cast<uint32_t>(data.size());
        });
        g_late_done.store(false);
        if (r.mod_modules) KV_I("vfx: %u particle shader(s) of mods passed their checks and are served (kiln/config/vfx.json \"shaders\": false turns them off)", r.mod_modules);
        KV_I("vfx: built %u Kiln VFX in %llu ms: VFX %u game + %u external + %u cooked of %u, meshes %u+%u of %u (%s%llu of %llu bytes free), sounds %u+%u of %u, curves %u+%u of %u; fingerprint ok",
             r.used_vfx, static_cast<unsigned long long>(GetTickCount64() - t0), g_game.vfx, lb.b.reserved, r.used_vfx, cap.vfx, g_game.meshes, r.used_meshes, cap.meshes, g_game.meshes == kvb::GameCounts{}.meshes ? "" : "about ",
             static_cast<unsigned long long>(cap.mesh_bytes - g_game.mesh_bytes - r.used_mesh_bytes), static_cast<unsigned long long>(cap.mesh_bytes), g_game.sounds,
             r.used_sounds, cap.sounds, g_game.curves, r.used_curves, cap.curves);
    } catch (const kiln::boot::Refusal&) {
        throw;  // a boot document: the boot generation's prepare refuses the mod
    } catch (const std::exception& e) {
        build_forget();
        lb.served = false;
        lb.b.built.clear();
        lb.off = std::string("building mods' VFX failed (") + e.what() + "): no Kiln VFX this session";
        KV_E("vfx: building mods' VFX failed (%s): no Kiln VFX this session", e.what());
        set_status("not checked", e.what(), nullptr);
        refuse_required(true, true, std::string("building mods' VFX failed (") + e.what() + ")");
        try {
            kvx::surface::publish({}, 0, 0, KILN_CAP_REASON_FAULTED, std::string("building mods' materials failed (") + e.what() + ")");
        } catch (...) {
        }
    }
}

uint32_t subsurface::built_count() {
    std::lock_guard lk(g_mu);
    return g_subsurface_count;
}

// A boot generation's prepared build that is not published (chapter 08): what kiln.assets serves for it goes, and nothing is known built.
void build_forget() {
    texpool::set_mods({});
    datastore::set_mods({});
    std::lock_guard lk(g_mu);
    if (g_assets) {
        g_assets->revert_owner(g_self);
        for (const Reskin& r : g_reskins)
            if (r.owner) g_assets->revert_owner(r.owner);
    }
    g_built.clear();
    g_subsurface_count = 0;
    g_reskins.clear();
    g_reskin_defs.clear();
    g_material_records.clear();
    g_surface_tags.clear();
    g_next_surface_tag = 1;
    g_file_records.clear();
    g_foreign.clear();
    g_own_checks.store(0);
    g_reskin_watch.store(false);
    g_late_done.store(true);
    g_off.store(false);
    g_status = "{}";
    ledger::forget();
    kvx::mp::forget();
    kvx::surface::forget();
    KV_I("vfx: the boot generation's prepared VFX and materials are taken back");
}

// The game resolves a VFX GUID through its own table, filled when it listed the VFX at start. That each of Kiln's resolves to the bytes Kiln
// served is checked once the system has them: a GUID that resolves to other data would play another effect (the game's or another
// mod's) under Kiln's name. Such a VFX is refused like an unknown one, so it shows nothing rather than something else.
void check_own_data() {
    if (g_own_checks.load(std::memory_order_acquire) <= 0) return;
    kvx::Game* game = kvx::core_game();
    if (!game || game->is_sim()) {
        g_own_checks.store(0);
        return;
    }
    std::vector<std::pair<kvb::Guid, Built>> vfx;
    {
        std::lock_guard lk(g_mu);
        for (const auto& [g, b] : g_built)
            if (b.served_size) vfx.emplace_back(g, b);
    }
    if (vfx.empty()) {
        g_own_checks.store(0);
        return;
    }
    if (game->is_registered(nullptr, vfx.front().first.b) != 1) {  // the game hasn't listed them yet
        if (g_own_checks.fetch_sub(1) == 1)
            KV_W("vfx: Kiln's VFX are not in the game's VFX table after 600 updates: whether they resolve to their own data was not checked");
        return;
    }
    g_own_checks.store(0);
    uint32_t own = 0;
    std::string other;
    std::vector<kvb::Guid> foreign;
    std::vector<uint8_t> buf;
    for (const auto& [g, b] : vfx) {
        if (b.served_size > kMaxVerifiedResourceBytes) continue;
        buf.assign(b.served_size, 0);
        const bool read = game->read_resource(nullptr, g.b, buf.data(), buf.size());
        if (read && bytes_hash(buf.data(), buf.size()) == b.served) {
            ++own;
            continue;
        }
        char text[40];
        kvx::guid_text(g.b, text);
        other += (other.empty() ? "" : ", ") + b.name + " (" + text + (read ? ")" : ", not readable)");
        foreign.push_back(g);
    }
    if (foreign.empty()) {
        KV_I("vfx: %u Kiln VFX resolve to their own data in the game's VFX table", own);
    } else if (!own) {
        // Not one matches: more likely this build keeps resources another way than that every VFX is wrong. Nothing is refused.
        KV_W("vfx: none of Kiln's %zu VFX reads back as the data Kiln served (%s): the check doesn't hold on this game build, nothing refused. Send kiln.log",
             vfx.size(), other.c_str());
    } else {
        {
            std::lock_guard lk(g_mu);
            g_foreign.insert(foreign.begin(), foreign.end());
        }
        g_any_foreign.store(true, std::memory_order_release);
        KV_E("vfx: %zu Kiln VFX resolve to other data in the game's VFX table and would play another effect: %s. They are refused (they show "
             "nothing); %u resolve to their own. Send kiln.log", foreign.size(), other.c_str(), own);
    }
}

// The resource budget's reading of the game's VFX table (ledger::observe), on this update thread, the one place kiln.vfx reads the
// game's memory for it: the count limit, count and state every 30 updates, and once the state is 2 what each of Kiln's VFX is
// there (in the map, with the bytes Kiln served). The membership check is a read of the map (Game::is_registered), never
// vfx/Resolve, which would acquire the resource. Readers of the budget copy what this publishes.
namespace {
std::atomic<uint32_t> g_observe_n{0};
std::mutex g_observe_mu;
void* g_observe_controller = nullptr;
std::vector<std::pair<ledger::Id, uint8_t>> g_verdicts;  // update thread only
bool g_verdicts_done = false;                            // update thread only
bool g_guard_said = false;                               // update thread only

void observe_registry(void* fxc) {
    std::lock_guard observation(g_observe_mu);
    if (fxc != g_observe_controller) {
        g_observe_controller = fxc;
        g_observe_n = 0;
        g_verdicts_done = false;
        ledger::observe({});
    }
    if (g_observe_n.fetch_add(1, std::memory_order_relaxed) % 30 != 0) return;
    kvx::Game* game = kvx::core_game();
    if (!game) { ledger::observe({}); return; }
    if (!game->has_guard()) {
        // the guard's map check failed or a read faulted: the map is not what the signatures promised, so nothing is read
        ledger::observe({});
        if (!g_guard_said) {
            g_guard_said = true;
            lower_rows(true, true, "the guard is off: the game's VFX map does not read as the signatures promised (kiln.log says why)",
                       KILN_CAP_REASON_FAULTED);
        }
        return;
    }
    Registry reg;
    if (!game->registry(fxc, &reg) || reg.init_state != 2) {
        ledger::observe({});
        return;
    }
    {
        std::vector<std::pair<kvb::Guid, Built>> vfx;
        {
            std::lock_guard lk(g_mu);
            for (const auto& [g, b] : g_built)
                if (b.served_size) vfx.emplace_back(g, b);
        }
        std::vector<std::pair<ledger::Id, uint8_t>> out;
        uint32_t own = 0, other = 0;
        std::vector<uint8_t> buf;
        for (const auto& [g, b] : vfx) {
            const int in_map = game->is_registered(fxc, g.b);
            if (in_map < 0) { ledger::observe({}); return; }  // not ready after all
            uint8_t v = ledger::kMissing;
            if (in_map == 1) {
                if (b.served_size > kMaxVerifiedResourceBytes) {
                    out.emplace_back(id_of(g), ledger::kUnchecked);
                    continue;
                }
                buf.assign(b.served_size, 0);
                v = !game->read_resource(fxc, g.b, buf.data(), buf.size()) ? ledger::kUnchecked
                    : bytes_hash(buf.data(), buf.size()) == b.served             ? ledger::kOwn
                                                                                 : ledger::kOther;
            }
            own += v == ledger::kOwn;
            other += v == ledger::kOther;
            out.emplace_back(id_of(g), v);
        }
        // as check_own_data: when not one matches, the comparison does not hold on this build, so none is proven either way
        if (!own && other)
            for (auto& [id, v] : out)
                if (v == ledger::kOther) v = ledger::kUnchecked;
        g_verdicts = std::move(out);
        if (!g_verdicts_done) KV_I("vfx: the game's VFX table: %llu of %u resources (state %u); %u of Kiln's %zu VFX in it with Kiln's bytes",
             static_cast<unsigned long long>(reg.count), reg.limit, reg.init_state, own, g_verdicts.size());
        g_verdicts_done = true;
    }
    ledger::Seen seen;
    seen.limit = reg.limit;
    seen.count = reg.count;
    seen.init_state = reg.init_state;
    seen.kiln = g_verdicts;
    ledger::observe(seen);
}
}  // namespace

void build_world_ended() {
    std::lock_guard observation(g_observe_mu);
    g_observe_controller = nullptr;
    g_observe_n = 0;
    g_verdicts_done = false;
    g_verdicts.clear();
    ledger::observe({});
}

void build_on_update(void* fxc) {
    check_own_data();
    observe_registry(fxc);
    if (g_late_done.load(std::memory_order_acquire)) return;
    bool expected = false;
    if (!g_late_done.compare_exchange_strong(expected, true)) return;
    try {
        // The shader binding list lives in vfx/vfx.gpc, a compressed resource, so it can only be read once the game has it resident.
        KilnAssetKey k{};
        const kvb::Guid gpc = kvb::vfx_gpc_guid();
        std::memcpy(k.guid, gpc.b, 16);
        k.type = kvb::kTypeGpc;
        const void* p = nullptr;
        size_t n = 0;
        if (g_assets->resource_data(&k, &p, &n) != KILN_OK || !p) {
            g_off.store(true);
            KV_W("vfx: vfx/vfx.gpc is not loaded: the binding list was not checked; mod particles are off this session; game VFX still work");
            return;
        }
        uint32_t built_for = 0;
        {
            std::lock_guard lk(g_mu);
            built_for = g_modules.layout;
        }
        const kvb::BindingCheck c = kvb::check_bindings(kvb::binding_layouts(), built_for, static_cast<const uint8_t*>(p), n);
        if (c.ok) {
            KV_I("vfx: the particle bindings match: layout %08x, %u bindings", c.hash, c.count);
            if (!c.decals_ok) {
                // the decal module was built for slots the game no longer has there: it must not run
                {
                    std::lock_guard lk(g_mu);
                    g_skip_decals = "this game build changed the decal list's bindings: " + c.decals_why;
                    g_skip_decals_reason = KILN_CAP_REASON_FAULTED;
                }
                g_decals_off.store(true);
                report_decals_row();
                KV_E("vfx: this game build changed the decal list's bindings (%s): effects with ground decals don't play until Kiln is updated; "
                     "other effects are not affected",
                     c.decals_why.c_str());
            } else if (!c.grass_ok) {
                // the same for the grass module; a definition from code after this is built without flattening
                {
                    std::lock_guard lk(g_mu);
                    g_modules.grass_off = "this game build changed the grass list's bindings: " + c.grass_why;
                }
                g_grass_off.store(true);
                report_decals_row();
                KV_E("vfx: this game build changed the grass list's bindings (%s): effects whose ground decals flatten grass don't play until Kiln "
                     "is updated; other effects are not affected",
                     c.grass_why.c_str());
            }
            return;
        }
        g_off.store(true);
        KV_E("vfx: this game build changed the particle bindings (%s): mod particles are off until Kiln is updated; game VFX still work",
             c.why.c_str());
    } catch (const std::exception& e) {
        g_off.store(true);
        KV_E("vfx: the late check failed (%s): mod particles are off this session; game VFX still work", e.what());
    }
}

bool build_refuses(const uint8_t guid[16]) {
    if (!g_off.load(std::memory_order_acquire) && !g_any_foreign.load(std::memory_order_acquire) && !g_decals_off.load(std::memory_order_acquire) &&
        !g_grass_off.load(std::memory_order_acquire))
        return false;
    kvb::Guid g;
    std::memcpy(g.b, guid, 16);
    std::lock_guard lk(g_mu);
    if (g_foreign.count(g)) return true;
    const auto it = g_built.find(g);
    if (it == g_built.end()) return false;
    return g_off.load(std::memory_order_acquire) || (g_decals_off.load(std::memory_order_acquire) && it->second.decals) ||
           (g_grass_off.load(std::memory_order_acquire) && it->second.grass);
}

int64_t build_one_shot_ns(const uint8_t guid[16], float speed) {
    kvb::Guid g;
    std::memcpy(g.b, guid, 16);
    std::lock_guard lk(g_mu);
    const auto it = g_built.find(g);
    return it == g_built.end() || !it->second.one_shot ? 0 : static_cast<int64_t>(static_cast<double>(it->second.length.at(speed)) * 1e9);
}

bool build_has_decals(const uint8_t guid[16]) {
    kvb::Guid g;
    std::memcpy(g.b, guid, 16);
    std::lock_guard lk(g_mu);
    const auto it = g_built.find(g);
    return it != g_built.end() && it->second.decals;
}

std::string build_name(const uint8_t guid[16]) {
    kvb::Guid g;
    std::memcpy(g.b, guid, 16);
    std::lock_guard lk(g_mu);
    const auto it = g_built.find(g);
    return it == g_built.end() ? std::string() : it->second.name;
}

namespace {
std::mutex g_lookup_mu;
kvx_lookup::Files g_lookup;  // the materials of the last mod's data files that a definition from code named one of

// The builder on one definition from code (define_json, define_vfx_result): a particle may name a material (`named`) of the mod's
// data files or one already kept from code, so those are read for it. The data files come first: the cook keeps the first of a name.
kvb::CookResult cook_code(kvb::ModInput m, const std::set<std::string>& named) {
    if (!named.empty()) {
        const fs::path d = to_path(m.dir);
        {
            std::lock_guard lk(g_lookup_mu);
            m.lookup_documents = g_lookup.of(m.dir, {d / L"blocks", d / L"blocks" / L"generated"}, [](const std::string& dir) {
                std::vector<std::string> out;
                kvb::ModInput all;
                if (read_mod(dir, fs::path(), &all))
                    for (const auto& [file, text] : all.documents)
                        if (std::string materials = kvx_lookup::materials_of(kvb::parse_relaxed(text)); !materials.empty()) out.push_back(std::move(materials));
                return out;
            });
        }
        std::vector<std::string> files;
        for (const std::string& name : named)
            if (auto file = kvx_lookup::pending_file(name)) files.push_back(std::move(*file));
        kvb::ModInput kept;
        kept.id = m.id;
        kvx_pending::Budget budget;
        add_pending(to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"pending", &kept, budget, &files);
        for (auto& [file, text] : kept.documents) m.lookup_documents.push_back(std::move(text));
    }
    kvb::CookOptions opt;
    shader_switches(&opt);
    kvb::ModuleSet modules;  // the boot build's, so a block built again names the same modules
    {
        std::lock_guard lk(g_mu);
        modules = g_modules;
    }
    opt.modules = &modules;
    opt.game = g_game;
    {
        std::lock_guard lk(g_mu);
        opt.skip_surfaces = g_skip_surfaces;  // what the boot's fingerprint turned off stays off for a definition from code
        opt.skip_decals = g_skip_decals;
        opt.first_surface_tag = g_next_surface_tag;
    }
    opt.known_surface_tag = [](const std::string& mod, const std::string& name, uint64_t definition) -> uint32_t {
        std::lock_guard lk(g_mu);
        const auto it = g_surface_tags.find({mod, name});
        return it != g_surface_tags.end() && it->second.definition == definition ? it->second.tag : 0;
    };
    opt.game_has_material = [](const kvb::Guid& g) { return g_game_materials.count(g) != 0; };
    opt.read_file = &read_all;
    opt.cache = disk_cache();
    opt.game_has_blob = game_has_blob;
    opt.threads = std::min(kvb::cook_threads(std::thread::hardware_concurrency()), 8u);  // the game is running
    // A material the boot build built from the same definition and the same file bytes is not built again (kvb::MaterialRecord):
    // the report is the same, without decoding its textures. The copy is taken under g_mu, the cook runs without it.
    opt.known_material = [copy = kvb::MaterialRecord{}](const std::string& mod, const std::string& name, uint64_t definition) mutable -> const kvb::MaterialRecord* {
        std::lock_guard lk(g_mu);
        const auto it = g_material_records.find({mod, name});
        if (it == g_material_records.end() || it->second.definition != definition) return nullptr;
        copy = it->second;
        return &copy;
    };
    opt.known_files = &g_file_records;  // an effect's files the boot build read and that are still the same are not built again
    if (g_api && g_api->side() == KILN_SIDE_CLIENT) opt.model_of = &kvx::mp::model_of;  // model particles (api-appearance D); not on a dedicated server
    kvb::CookResult r = kvb::cook_mods({std::move(m)}, opt);
    if (g_api && g_self) kvx::mp::start(g_api, g_self);
    return r;
}
}  // namespace

KilnResult build_define_json(KilnOwner owner, KilnStr json, char* report, size_t cap, size_t* out_len) {
    KilnResult rc = KILN_OK;
    std::string text;
    // the asset registry's references of the blocks (declared after kiln.vfx's lock is let go: kiln.assets takes its own)
    struct Ref {
        std::string mod, name;
        kvb::Guid guid;
        const char* state;
    };
    std::vector<Ref> refs;
    try {
        const ojson doc = kvb::parse_relaxed(std::string(json.ptr, json.len));
        ojson result = ojson::object();
        // {"format": 1, "mod": id, "release": true}: Kiln.Blocks saw the mod unload. Its reskins go, as when its owner is revoked: this covers
        // a mod whose blocks are compiled under an owner of Kiln's (data files only, or code that never defines a block).
        if (doc.is_object() && doc.contains("release") && doc["release"].is_boolean() && doc["release"].get<bool>() && doc.contains("mod") &&
            doc["mod"].is_string()) {
            const std::string mod = doc["mod"].get<std::string>();
            uint32_t released = 0;
            {
                std::lock_guard lk(g_mu);
                released = reskin_release_locked(mod);
            }
            // its VFX stay in the game's table for the process: the budget counts them reserved until a block of the mod compiles
            const uint32_t kept_for_mod = ledger::release(mod);
            result["ok"] = true;
            result["released"] = released;
            result["vfxKept"] = kept_for_mod;
            text = result.dump();
            if (out_len) *out_len = text.size();
            if (report && cap) {
                const size_t n = text.size() < cap - 1 ? text.size() : cap - 1;
                std::memcpy(report, text.data(), n);
                report[n] = 0;
                if (cap <= text.size()) rc = KILN_ERR_BUFFER_TOO_SMALL;
            }
            return rc;
        }
        const auto section_ok = [&](const char* key) { return !doc.contains(key) || doc[key].is_object(); };
        if (doc.is_discarded() || !doc.is_object() || !doc.contains("mod") || !doc["mod"].is_string() || !doc.contains("dir") || !doc["dir"].is_string() ||
            !section_ok("vfx") || !section_ok("materials") || (!doc.contains("vfx") && !doc.contains("materials"))) {
            rc = KILN_ERR_INVALID_ARGUMENT;
            result["ok"] = false;
            result["errors"] = ojson::array({"expected {\"format\": 1, \"mod\": id, \"dir\": folder, \"vfx\": {...}, \"materials\": {...}}"});
        } else {
            kvb::ModInput m;
            m.id = doc["mod"].get<std::string>();
            m.dir = doc["dir"].get<std::string>();
            m.side = "client";  // the manifest's rule was checked when the mod loaded
            ojson only = ojson::object();
            only["format"] = 1;
            if (doc.contains("vfx")) only["vfx"] = doc["vfx"];
            if (doc.contains("materials")) only["materials"] = doc["materials"];
            m.documents.emplace_back("code", only.dump());
            const kvb::CookResult r = cook_code(m, kvx_lookup::named(only));
            if (r.materials_reused) KV_D("vfx: %s: %u material(s) as the boot build made them (same definition and files)", m.id.c_str(), r.materials_reused);
            if (r.textures_reused || r.shaders_reused || r.textures_built || r.shaders_linked)
                KV_D("vfx: %s: particle textures %u as the boot build made them, %u built; particle shaders %u and %u", m.id.c_str(), r.textures_reused,
                     r.textures_built, r.shaders_reused, r.shaders_linked);
            result = kvb::report_json(r);
            if (!r.errors.empty() || !r.refused_mods.empty()) rc = KILN_ERR_INVALID_ARGUMENT;
            const fs::path pending = to_path(api_path(KILN_PATH_DATA)) / L"vfx" / L"pending" / to_path(m.id);
            std::unique_lock lk(g_mu);
            // a definition kept for the next start: written whole or not at all (kiln_capacity_util.hpp write_atomic); a receipt whose
            // stored definition the file held is superseded by another content (ledger::kept)
            const auto keep = [&](const char* section, const std::string& name, const std::string& file, uint64_t definition) {
                ojson one = ojson::object();
                one["format"] = 1;
                one[section] = ojson::object();
                one[section][name] = doc[section][name];
                // The observer also takes g_mu. Storage must not hold it, even on the legacy path.
                const fs::path path = pending / to_path(file);
                const std::string bytes = one.dump(1);
                if (bytes.size() > kvx_pending::kFileBytes) {
                    KV_W("vfx: %s:%s: can't keep it for the next start: exceeds 65536-byte pending file bound",m.id.c_str(),name.c_str());
                    return;
                }
                lk.unlock();
                std::unique_lock storage(kvx::pending_io_mutex());
                const bool wrote = kiln::capacity::write_atomic(path, bytes);
                lk.lock();
                if (!wrote) {
                    KV_W("vfx: %s:%s: can't keep it for the next start", m.id.c_str(), name.c_str());
                    return;
                }
                if (std::strcmp(section, "vfx") == 0) ledger::kept(m.id, name, definition);
            };
            if (rc == KILN_OK && (!r.blocks.empty() || !r.materials.empty())) ledger::activate(m.id);  // a block of the mod compiles: it is loaded
            for (size_t i = 0; i < r.blocks.size(); ++i) {
                const kvb::BuiltBlock& b = r.blocks[i];
                const auto it = g_built.find(b.guid);
                if (it != g_built.end() && it->second.definition == b.definition) {
                    result["blocks"][i]["status"] = "registered";
                    refs.push_back({m.id, b.name, b.guid, "registered"});
                    continue;
                }
                // The game enumerates VFX once: this one is there from the next start.
                result["blocks"][i]["status"] = "pending";
                refs.push_back({m.id, b.name, b.guid, "pending: registered from the next start"});
                keep("vfx", b.name, b.name + ".json", b.definition);
            }
            for (size_t i = 0; i < r.materials.size(); ++i) {
                const kvb::BuiltMaterialBlock& b = r.materials[i];
                if (b.edits && !b.subsurface) {  // disabled edit: the original already draws and there is no override to attach
                    result["materials"][i]["status"] = "registered";
                    continue;
                }
                const auto it = g_built.find(b.guid);
                const auto rd = g_reskin_defs.find({m.id, b.guid});
                if (b.replaces ? rd != g_reskin_defs.end() && rd->second == b.definition : it != g_built.end() && it->second.definition == b.definition) {
                    result["materials"][i]["status"] = "registered";
                    if (b.effect == kvb::kEffectGrid) {
                        // A transparent surface draws with the hook this start linked (or the tinted grid): the surface module is made once, at boot.
                        const auto st = g_surface_tags.find({m.id, b.name});
                        const bool served = st != g_surface_tags.end() && st->second.hook;
                        result["materials"][i]["hook"] = served;
                        if (b.hook != served || (b.hook && !(b.hook_hash == st->second.hook_hash))) {
                            result["materials"][i]["shader"] = "pending";
                            result["warnings"].push_back("materials." + b.name + ".shader: " + b.shader + ": not the hook this start linked: it draws " +
                                                         (served ? "with the hook it started with" : "the game's grid in its tint") +
                                                         ", and as now from the next start");
                        } else {
                            result["materials"][i]["shader"] = served ? "linked" : "stock";
                        }
                    }
                    // The reskin is now this mod's: unloading the mod takes it off (reskin_tick).
                    if (b.replaces && !reskin_attach_locked(m.id, b.guid, owner)) {
                        result["materials"][i]["status"] = "refused";
                        result["errors"].push_back("materials." + b.name + ".replaces: material owner has been revoked or the replacement is unavailable");
                        rc = KILN_ERR_INVALID_ARGUMENT;
                    }
                    continue;
                }
                // The renderer lists the textures of every material once at boot, and a texture it didn't list is fatal: this one is there from the next start.
                result["materials"][i]["status"] = "pending";
                if (b.effect == kvb::kEffectGrid) result["materials"][i]["shader"] = "pending";  // its hook, too, is linked from the next start
                keep("materials", b.name, "material-" + b.name + ".json", b.definition);
            }
        }
        text = result.dump();
        for (const Ref& r : refs) declare_vfx_ref(owner, r.mod, r.name, r.guid, r.state);
    } catch (const std::exception& e) {
        rc = KILN_ERR_INTERNAL;
        text = std::string("{\"ok\":false,\"errors\":[\"") + e.what() + "\"]}";
    }
    if (out_len) *out_len = text.size();
    if (report && cap) {
        const size_t n = text.size() < cap - 1 ? text.size() : cap - 1;
        std::memcpy(report, text.data(), n);
        report[n] = 0;
        if (cap <= text.size() && rc == KILN_OK) rc = KILN_ERR_BUFFER_TOO_SMALL;
    }
    return rc;
}

KilnResult build_status_json(char* buf, size_t cap, size_t* out_len) {
    std::lock_guard lk(g_mu);
    if (out_len) *out_len = g_status.size();
    if (!buf || cap <= g_status.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, g_status.data(), g_status.size());
    buf[g_status.size()] = 0;
    return KILN_OK;
}

// ---- the resource budget's C members (kiln_vfx.h, since 0.2.0-dev.29; package 17a S2) -----------------------------------------

void budget_start(const KilnApi* api, KilnOwner self) {
    if (!g_api) g_api = api;
    if (!g_self) g_self = self;
    Game* game = core_game();
    Row b, r;
    {
        std::lock_guard lk(g_rows_mu);
        g_rows_started = true;
        if (!game) g_budget_row = {"kiln.vfx has no game layer here", KILN_CAP_REASON_SERVICE_MISSING};
        else if (const char* why = game->registry_missing()) g_budget_row = {why, KILN_CAP_REASON_SYMBOL_MISSING};
        else g_budget_row = {};
        if (!g_budget_row.off.empty()) g_registration_row = g_budget_row;
        else if (const char* why = game->bytes_missing()) g_registration_row = {why, KILN_CAP_REASON_SYMBOL_MISSING};
        else g_registration_row = {};
        b = g_budget_row, r = g_registration_row;
    }
    ledger::set_available(b.off.empty(), r.off.empty());
    report_row("vfx.budget", b);
    report_row("blocks.vfx_registration", r);
    report_decals_row();
}

KilnResult build_resource_budget(KilnCapacityInfo* out) {
    if (!out || out->size < sizeof(KilnCapacityInfo)) return KILN_ERR_INVALID_ARGUMENT;
    return ledger::budget(out);
}

namespace {
KilnResult answer(KilnResult rc, const std::string& rep, char* report, size_t cap, size_t* out_len) {
    const size_t n = rep.size() < cap ? rep.size() : cap - 1;  // a report is under kReportMax, and cap is at least that
    std::memcpy(report, rep.data(), n);
    report[n] = 0;
    if (out_len) *out_len = rep.size();
    return rc;
}
}  // namespace

KilnResult build_define_vfx_result(KilnOwner owner, KilnStr name, KilnStr json, uint32_t timing, KilnDefinitionReply* out, char* report, size_t cap,
                                   size_t* out_len) {
    if (out_len) *out_len = ledger::kReportMax;
    if (!report || cap < ledger::kReportMax) return KILN_ERR_BUFFER_TOO_SMALL;  // before anything is read or changed
    std::string rep;
    KilnResult rc = KILN_OK;
    const auto bad = [&](const std::string& why) {
        rep = ledger::report_json(why, {});
        rc = KILN_ERR_INVALID_ARGUMENT;
    };
    try {
        const std::string block_name = name.ptr ? std::string(name.ptr, name.len) : std::string();
        const ojson doc = json.ptr ? kvb::parse_relaxed(std::string(json.ptr, json.len)) : ojson();
        const bool shape = doc.is_object() && doc.contains("mod") && doc["mod"].is_string() && doc.contains("dir") && doc["dir"].is_string() &&
                           doc.contains("block") && doc["block"].is_object() &&
                           (!doc.contains("format") || (doc["format"].is_number_integer() && doc["format"].get<int>() == 1));
        if (!out || out->size < sizeof(KilnDefinitionReply)) {
            bad("the answer struct is missing or smaller than KilnDefinitionReply");
        } else if (timing != KILN_DEFINE_REQUIRE_REGISTERED && timing != KILN_DEFINE_ALLOW_NEXT_START) {
            bad("timing " + std::to_string(timing) + " is not REQUIRE_REGISTERED (0) or ALLOW_NEXT_START (1)");
        } else if (!ledger::valid_name(block_name)) {
            bad("\"" + block_name + "\" is not a block name (letters, digits, '-', '_', '.'; at most 128)");
        } else if (!shape) {
            bad("expected {\"format\": 1, \"mod\": id, \"dir\": folder, \"block\": {...one VFX block...}}");
        } else if (!ledger::valid_mod(doc["mod"].get<std::string>())) {
            bad("\"" + doc["mod"].get<std::string>() + "\" is not a mod id");
        } else if (!ledger::registration_available()) {
            rc = KILN_ERR_UNAVAILABLE;
            rep = ledger::report_json("blocks.vfx_registration is off in this process (Capabilities.Why says why)", {});
        } else {
            kvb::ModInput m;
            m.id = doc["mod"].get<std::string>();
            m.dir = doc["dir"].get<std::string>();
            m.side = "client";  // the manifest's rule was checked when the mod loaded
            ojson only = ojson::object();
            only["format"] = 1;
            only["vfx"] = ojson::object();
            only["vfx"][block_name] = doc["block"];
            m.documents.emplace_back("code", only.dump());
            // the same validation and builder as a blocks file; a block it refuses is a bad argument, as for define_json
            const kvb::CookResult r = cook_code(m, kvx_lookup::named(only));
            const auto built = std::find_if(r.blocks.begin(), r.blocks.end(), [&](const kvb::BuiltBlock& b) { return b.name == block_name; });
            if (!r.errors.empty()) bad(r.errors.front());
            else if (!r.refused_mods.empty()) bad(r.refused_mods.front());
            else if (built == r.blocks.end()) bad("kiln.vfx did not build it and did not say why");
            else {
                ledger::Request q;
                q.mod = m.id;
                q.name = block_name;
                q.guid = id_of(built->guid);
                q.definition = built->definition;
                q.block = doc["block"].dump();  // in its own key order: the builder hashes this text, a pending file stores it
                q.canonical = nlohmann::json::parse(q.block).dump();
                q.timing = timing;
                // post() refuses a revoked owner; for a live one it queues a no-op task (the probe reskins use)
                q.owner_live = owner != 0 && g_api && g_api->post(owner, &reskin_noop, nullptr) != KILN_ERR_REVOKED;
                q.warnings = r.warnings;
                rc = ledger::define(q, out, &rep);
                if (rc == KILN_OK && (out->disposition == KILN_DEFINITION_REGISTERED || out->disposition == KILN_DEFINITION_ACCEPTED_NEXT_START))
                    declare_vfx_ref(owner, m.id, block_name, built->guid,
                                    out->disposition == KILN_DEFINITION_REGISTERED ? "registered" : "pending: registered from the next start");
                if (rc == KILN_OK)
                    KV_I("vfx: %s: vfx %s defined with an answer: %s", m.id.c_str(), block_name.c_str(),
                         out->disposition == KILN_DEFINITION_REGISTERED          ? "registered"
                         : out->disposition == KILN_DEFINITION_ACCEPTED_NEXT_START ? "accepted for the next start"
                         : out->disposition == KILN_DEFINITION_RETAINED          ? "retained"
                                                                                 : "refused");
            }
        }
    } catch (const std::exception& e) {
        rc = KILN_ERR_INTERNAL;
        rep = ledger::report_json(e.what(), {});
    }
    return answer(rc, rep, report, cap, out_len);
}

KilnResult build_vfx_registration(KilnOwner, const uint8_t registration_id[16], KilnDefinitionReply* out, char* report, size_t cap, size_t* out_len) {
    if (out_len) *out_len = ledger::kReportMax;
    if (!report || cap < ledger::kReportMax) return KILN_ERR_BUFFER_TOO_SMALL;
    std::string rep;
    KilnResult rc = KILN_OK;
    try {
        rc = ledger::receipt(registration_id, out, &rep);
    } catch (const std::exception& e) {
        rc = KILN_ERR_INTERNAL;
        rep = ledger::report_json(e.what(), {});
    }
    return answer(rc, rep, report, cap, out_len);
}

}  // namespace kvx
