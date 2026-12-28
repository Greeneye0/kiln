// SPDX-License-Identifier: MIT
// gate: binder assets (the asset registry's back-end: the game's resource service, content reader and UI cache answer its served layers)
// gate: raw-function KERNEL32.dll IAT patches (CreateFileW, CreateIoCompletionPort, ReadFile, CloseHandle, GetProcAddress) and assets/ContentSubmit presence anchor
// kiln.assets: hooks on the game's resource service, its content reader and the UI texture cache.
// Evidence and layouts: docs/re/resources.md. Symbols: sigdb/symbols/{server,client}.d/assets.json.
//
// Resources (assets.resources): the service object S keeps function pointers in slots; every caller goes through
// them, so hooking the slot targets covers every lookup:
//   ResourceByKey  (S+0x7d8)  u32* (u32* out, S*, const ResourceId*)      key -> handle (1-based, 0 = none)
//   ResourceData   (S+0x7e8)  DataSpan* (DataSpan* out, S*, u32 handle)     handle -> {data, size, {0,1}}
//   ResourceKeyOf  (S+0x7e0)  KeyOfResult* (out, S*, u32 handle)           handle -> ResourceId
//   ResourcesByType(S+0x7d0)  TypeList* (out, S*, u32 type, u32* opt)      every ResourceId of a type
// New resources get synthetic handles (kSynthBase + n); overrides keep the game's handle and swap the data.
//
// Content (assets.content): ContentSubmit looks a ContentHash up in the KFC content map (KfcContentMap(reader) =
// header + 0x30: {buckets, keys, values} self-relative arrays; bucket = hash0 & (n-1); value {u48 offset,
// u16 container, u32 0, u32 0}). A merged map points mod blobs and overridden game hashes at an extra AsyncIoCreate
// path. The memory backend answers ReadFile on an empty placeholder and posts IOCP completions. The disk backend (the
// default on a Windows 11 client since 0.2.0-dev.33.20) supplies a verified file that the game reads directly. The stock path leaves the map and queue unchanged.
//
// UI icons (assets.ui_icons, client): UiTexturePopulate(cache) runs every UI frame and returns while the byte
// cache+uitex.populated is 1; else it lists every UiTextureResource (ResourcesByType) and inserts unknown keys.
// Kiln clears the byte when new icon keys wait, so the game inserts them itself on its own thread.
#include <windows.h>
#include <winternl.h>
#include <psapi.h>

#include <algorithm>
#include <cstdio>

#include "assets.h"
#include "container_disk.h"
#include "game_functions/assets.g.h"
#include "iat_reassert.h"
#include "ioring_gate.h"
#include "resource_room.h"
#include "services/kiln_hooks.h"
#include "vfx_preflight.h"

namespace ka {

std::atomic<uintptr_t> g_S{0};
std::atomic<uint16_t> g_container_index{0xFFFF};
std::wstring g_container_path;

namespace {

namespace gf = kiln::gate::functions;

struct Sym {
    uintptr_t submit = 0;
    int64_t populated = 0, uitex_res = 0, uitex_map = 0, free_count = 0;
} Y;

bool g_res_on = false, g_content_on = false, g_ui_on = false;
std::string g_res_why, g_content_why, g_ui_why;
int64_t g_kfc_header = 0x60, g_kfc_cmap = 0x30;
int64_t g_kfc_reader = 0;  // sigdb assets/svc.reader: where S keeps the content reader (since 0.2.0-dev.32.16; 0: unknown)

struct AssetsSubs {
    gf::Subscription init_before;
    gf::Subscription init_after;
    gf::Subscription by_key_before;
    gf::Subscription data_before;
    gf::Subscription key_of_before;
    gf::Subscription by_type_after;
    gf::Subscription cmap_after;
    gf::Subscription io_create_override;
    gf::Subscription populate_before;
    gf::Subscription populate_after;
};
AssetsSubs& subs() {
    static auto* s = new AssetsSubs;
    return *s;
}

struct BoolGuard {
    bool& flag;
    bool prev;
    explicit BoolGuard(bool& f) : flag(f), prev(f) { flag = true; }
    ~BoolGuard() { flag = prev; }
};

thread_local bool tl_bypass_by_key = false;
thread_local bool tl_bypass_data = false;
thread_local bool tl_bypass_key_of = false;
thread_local bool tl_bypass_by_type = false;
thread_local bool tl_bypass_cmap = false;

bool rd(uintptr_t a, void* out, size_t n) {
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(a), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool copy_vfx_keys(const uint8_t* keys, uint64_t count, std::vector<Key>* out) {
    out->clear();
    if (count > kVfxMaxListedKeys || (count && !keys)) return false;
    try {
        std::vector<uint8_t> raw(static_cast<size_t>(count) * 32);
        if (count && !rd(reinterpret_cast<uintptr_t>(keys), raw.data(), raw.size())) return false;
        out->resize(static_cast<size_t>(count));
        for (size_t i = 0; i < count; ++i) {
            std::memcpy(&(*out)[i], raw.data() + i * 32, sizeof(Key));
            if ((*out)[i].type != kVfxType) { out->clear(); return false; }
        }
        return true;
    } catch (...) { out->clear(); return false; }
}

void note_S(uintptr_t S) {
    uintptr_t cur = g_S.load(std::memory_order_relaxed);
    if (cur == S || !S) return;
    if (cur == 0 && store_note_resource_system(S)) {
        LOGI("assets: resource service at %p (first seen in a lookup)", reinterpret_cast<void*>(S));
        on_resource_system_ready(S);
    }
}

// ---- room for the game's resource data (resource_room.h) ------------------------------------------------------------
// The settings the game hands ResourceInit: {address, size} of the area for the unpacked data, and {text, length} of the .kfc's
// path (sigdb assets/init.area and assets/init.kfc, feature assets.resource_room). 0: unknown on this build.
int64_t g_init_area = 0, g_init_kfc = 0;

struct KfcFile final : room::Source {
    HANDLE h = INVALID_HANDLE_VALUE;
    // A writer already at work makes this open fail. Keep the header and both lists on the same, unchanged file.
    explicit KfcFile(const std::string& path)
        : h(CreateFileW(widen(path).c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr)) {}
    ~KfcFile() override {
        if (h != INVALID_HANDLE_VALUE) CloseHandle(h);
    }
    uint64_t size() override {
        LARGE_INTEGER n{};
        return h != INVALID_HANDLE_VALUE && GetFileSizeEx(h, &n) ? static_cast<uint64_t>(n.QuadPart) : 0;
    }
    bool read(uint64_t at, void* out, size_t n) override {
        OVERLAPPED o{};
        o.Offset = static_cast<DWORD>(at), o.OffsetHigh = static_cast<DWORD>(at >> 32);
        DWORD got = 0;
        return n <= MAXDWORD && ReadFile(h, out, static_cast<DWORD>(n), &got, &o) && got == n;
    }
};

struct ProcessMemory final : room::Memory {
    bool query(uintptr_t at, room::Region* out) override {
        MEMORY_BASIC_INFORMATION m{};
        if (!VirtualQuery(reinterpret_cast<void*>(at), &m, sizeof m)) return false;
        out->base = reinterpret_cast<uintptr_t>(m.BaseAddress), out->size = m.RegionSize;
        out->free = m.State == MEM_FREE;
        out->alloc = out->free ? 0 : reinterpret_cast<uintptr_t>(m.AllocationBase);
        out->plain = m.State == MEM_COMMIT && m.Type == MEM_PRIVATE && m.Protect == PAGE_READWRITE &&
                     m.AllocationProtect == PAGE_READWRITE;
        // The game's optional large pages are resident and cannot be decommitted like ordinary private pages.
        if (out->plain) {
            PSAPI_WORKING_SET_EX_INFORMATION page{reinterpret_cast<void*>(at), {}};
            if (QueryWorkingSetEx(GetCurrentProcess(), &page, sizeof page) && page.VirtualAttributes.Valid &&
                page.VirtualAttributes.LargePage) out->plain = false;
        }
        return true;
    }
    uintptr_t alloc(uintptr_t at, uint64_t size) override {
        return reinterpret_cast<uintptr_t>(VirtualAlloc(reinterpret_cast<void*>(at), size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    }
    bool release(uintptr_t at) override { return VirtualFree(reinterpret_cast<void*>(at), 0, MEM_RELEASE) != 0; }
    bool decommit(uintptr_t at, uint64_t size) override { return VirtualFree(reinterpret_cast<void*>(at), size, MEM_DECOMMIT) != 0; }
};

struct InitArea {
    uintptr_t at;
    uint64_t size;
};

// Right before the game opens its .kfc and unpacks into the area: whoever rewrites the files at the start is done by now.
void make_resource_room(uintptr_t cfg) {
    InitArea area{}, text{};
    const bool known = cfg && g_init_area > 0 && g_init_kfc > 0;
    std::string path;
    if (known) {
        if (!rd(cfg + static_cast<uintptr_t>(g_init_area), &area, sizeof area) || !area.at || !area.size ||
            !rd(cfg + static_cast<uintptr_t>(g_init_kfc), &text, sizeof text) || !text.at || !text.size || text.size >= 32768) {
            LOGW("assets: Kiln can't read the game's resource settings. The game keeps its own room");
            return;
        }
        path.resize(static_cast<size_t>(text.size));
        if (!rd(text.at, path.data(), path.size()) || path.find('\0') != std::string::npos) {
            LOGW("assets: Kiln can't read the game's .kfc path. The game keeps its own room");
            return;
        }
    } else {
        // The default file can only supply a diagnostic. Never resize for a guessed path.
        path = api_path(KILN_PATH_GAME);
        if (path.empty()) {
            LOGW("assets: Kiln can't find the game's .kfc. The game keeps its own room");
            return;
        }
        path += g_client ? "\\enshrouded.kfc" : "\\enshrouded_server.kfc";
    }
    room::Need need;
    {
        KfcFile file(path);
        need = room::needed(file);
    }  // close before any logging or allocation
    if (!need.why.empty()) {
        LOGW("assets: Kiln can't measure the game's resource data from the .kfc (%s). The game keeps its own room", need.why.c_str());
        return;
    }
    const std::string needs = room::digits(need.bytes);
    if (!known) {
        if (need.bytes > room::kUsualRoom)
            LOGW("assets: the default .kfc unpacks to %s bytes. The game usually has room for %s. Kiln can't make more room this time. "
                 "The game may stop at its start. Fewer data mods need less", needs.c_str(), room::digits(room::kUsualRoom).c_str());
        else
            LOGI("assets: the default .kfc unpacks to %s bytes. Kiln can't check the game's room for it this time", needs.c_str());
        return;
    }
    const std::string had = room::digits(area.size);
    if (need.bytes <= area.size) {
        LOGI("assets: the game's resource data unpacks to %s bytes and fits the game's room of %s", needs.c_str(), had.c_str());
        return;
    }
    ProcessMemory memory;
    const uintptr_t slot = cfg + static_cast<uintptr_t>(g_init_area);
    room::Region settings;
    const bool writable = memory.query(slot, &settings) && settings.plain && settings.alloc != area.at &&
                          slot >= settings.base && settings.size >= sizeof area && slot - settings.base <= settings.size - sizeof area;
    const room::Made made = writable ? room::make(memory, area.at, area.size, need.bytes)
                                     : room::Made{area.at, area.size, "the game's settings are not writable"};
    const InitArea now{made.at, made.size};
    if (made.why.empty()) std::memcpy(reinterpret_cast<void*>(slot), &now, sizeof now);
    if (!made.why.empty())
        LOGW("assets: the game's resource data unpacks to %s bytes, more than the game's room of %s, and Kiln could not make more (%s): the game "
             "may stop at its start. Fewer data mods need less", needs.c_str(), had.c_str(), made.why.c_str());
    else
        LOGI("assets: the game's resource data unpacks to %s bytes, more than the game's room of %s: Kiln made room for %s%s", needs.c_str(),
             had.c_str(), room::digits(made.size).c_str(), made.at == area.at ? "" : " at another address");
}

void check_resource_room(uintptr_t cfg) {
    try {
        make_resource_room(cfg);
    } catch (...) {  // no memory for a text: the game goes on with what its settings say
        LOGW("assets: Kiln couldn't finish checking the room for the game's resource data");
    }
}

void on_init_before(gf::assets::resourceInit::BeforeEvent& ev) {
    if (!ev.cancelled() && ev.cfg) check_resource_room(reinterpret_cast<uintptr_t>(ev.cfg));
}

// ---- resources --------------------------------------------------------------------------------------------------
void on_init_after(gf::assets::resourceInit::AfterEvent& ev) {
    if (ev.cancelled()) return;
    const auto S = reinterpret_cast<uintptr_t>(ev.store);
    if (ev.result()) {
        if (store_note_resource_system(S)) {
            LOGI("assets: resource service %p initialized", reinterpret_cast<void*>(S));
            on_resource_system_ready(S);
        }
    } else {
        LOGW("assets: the game's resource service failed to initialize");
    }
}

void on_by_key_before(gf::assets::resourceByKey::BeforeEvent& ev) {
    if (tl_bypass_by_key || !ev.key32) return;
    const uint64_t bloom = g_res_new_type_bloom.load(std::memory_order_acquire);
    if (!bloom) return;
    Key k;
    std::memcpy(&k, ev.key32, sizeof k);
    const uint64_t want = type_bloom_mask(k.type);
    if ((bloom & want) != want) return;
    ReadGuard g;
    if (const ResView* v = g_res.load(kEbrLoad); v && v->any_keys()) {
        if (const Served* sv = v->key(k); sv && sv->is_new) {
            *static_cast<uint32_t*>(ev.out) = sv->handle;
            ev.cancel(ev.out);
            return;
        }
    }
}

void on_data_before(gf::assets::resourceData::BeforeEvent& ev) {
    if (tl_bypass_data) return;
    // Fast-path vanilla handles (< kSynthBase): when 0 vanilla overrides are served, return with 1 atomic load
    // and zero ReadGuard or hash-table probes. Higher handles always enter ReadGuard: a stale synthetic handle whose
    // resource was removed still answers "not available" instead of hitting the game, and another loader's handle that
    // Kiln serves nothing for goes on to that loader.
    if (ev.handle < kSynthBase) {
        if (g_res_vanilla_overrides.load(std::memory_order_acquire) == 0) return;
    }
    auto* out = static_cast<DataSpan*>(ev.out);
    ReadGuard g;
    if (const ResView* v = g_res.load(kEbrLoad)) {
        if (const Served* sv = v->handle(ev.handle)) {
            out->data = sv->data;  // the bytes are never freed
            out->size = sv->size;
            out->flags = 0x100000000ull;
            ev.cancel(ev.out);
            return;
        }
        if (own_synth(ev.handle)) {  // a synthetic handle whose resource was taken off: "not available", like the game
            out->data = nullptr, out->size = 0, out->flags = 0;
            ev.cancel(ev.out);
            return;
        }
    }
}

void on_key_of_before(gf::assets::resourceKeyOf::BeforeEvent& ev) {
    if (tl_bypass_key_of || !own_synth(ev.handle) || (g_res_hook_mask.load(std::memory_order_acquire) & kResHookEverNew) == 0) return;
    ReadGuard g;
    if (const ResView* v = g_res.load(kEbrLoad)) {
        auto* out = static_cast<KeyOfResult*>(ev.out);
        std::memset(out, 0, sizeof *out);
        if (const Key* k = v->synth(ev.handle)) std::memcpy(out->key, k, sizeof(Key));
        else out->error = 0x12;
        ev.cancel(ev.out);
        return;
    }
}

void merge_by_type_out(TypeList* out, uint32_t type) {
    if (type == kVfxType) {
        // Other loaders may change their enumeration without changing our snapshot generation. Recheck the
        // actual originals on every VFX enumeration, and preserve them if we cannot safely add our keys.
        std::vector<ResourceRegistration> omitted;
        VfxTrim trim;
        const char* why = nullptr;
        {
            ReadGuard g;
            const ResView* s = g_res.load(kEbrLoad);
            if (!s || !s->any_new()) return;
            std::vector<Key> original, added, merged;
            try {
                s->new_keys(type, &added);
                if (out->error || !copy_vfx_keys(out->keys, out->count, &original)) {
                    why = "original VFX type enumeration unreadable or unsupported";
                    vfx_omitted(*s, added, {}, &omitted);
                } else {
                    std::lock_guard lock(s->merged_mu);
                    const VfxListing listing = vfx_listing();
                    if (auto it = s->merged.find(type); it != s->merged.end() && s->vfx_capacity == listing.capacity &&
                                                        s->vfx_final == listing.final && s->vfx_original == original) {
                        out->keys = it->second->data();
                        out->count = it->second->size() / 32;
                        return;
                    }
                    vfx_list(*s, original, added, listing.capacity, &merged, &trim);
                    if (!listing.final) trim.mods.clear();  // the table may still turn out to hold them
                    if (added.empty() && original.size() == merged.size()) return;
                    auto v = std::make_unique<std::vector<uint8_t>>(merged.size() * 32, 0);
                    for (size_t i = 0; i < merged.size(); ++i) std::memcpy(v->data() + i * 32, &merged[i], sizeof(Key));
                    s->merged[type] = v.get();
                    s->vfx_original = std::move(original);
                    s->vfx_capacity = listing.capacity;
                    s->vfx_final = listing.final;
                    out->keys = v->data();
                    out->count = merged.size();
                    v.release();  // the game retains these lists
                }
            } catch (...) {
                why = "merged VFX enumeration could not be built";
                // The original list is still returned. Capture what did not reach it, if allocation permits.
                try { vfx_omitted(*s, added, original, &omitted); } catch (...) {}
            }
        }
        // Taking the store lock inside the reader/merged mutex can deadlock a snapshot publisher.
        if (why) report_vfx_omissions(omitted, why);
        else if (!trim.mods.empty()) report_vfx_trim(trim.mods, trim.room, trim.left);
        return;
    }
    ReadGuard g;
    const ResView* s = g_res.load(kEbrLoad);
    if (!s || !s->any_new()) return;
    std::lock_guard lock(s->merged_mu);
    auto mit = s->merged.find(type);
    if (mit == s->merged.end()) {
        std::vector<Key> added;
        s->new_keys(type, &added);
        if (added.empty()) return;
        auto* v = new std::vector<uint8_t>();  // the game keeps the list it is given: never freed
        const uint64_t n = out->keys ? out->count : 0;
        v->resize((n + added.size()) * 32);
        if (n) std::memcpy(v->data(), out->keys, n * 32);
        for (size_t i = 0; i < added.size(); ++i) {
            std::memset(v->data() + (n + i) * 32, 0, 32);
            std::memcpy(v->data() + (n + i) * 32, &added[i], sizeof(Key));
        }
        mit = s->merged.emplace(type, v).first;
    }
    out->error = 0;
    out->zero = 0;
    out->keys = mit->second->data();
    out->count = mit->second->size() / 32;
}

void on_by_type_after(gf::assets::resourcesByType::AfterEvent& ev) {
    if (tl_bypass_by_type || ev.cancelled() || (g_res_hook_mask.load(std::memory_order_acquire) & kResHookNew) == 0) return;
    merge_by_type_out(static_cast<TypeList*>(ev.out), ev.typeHash);
    ev.set_result(ev.out);
}

// ---- content: the merged content map -----------------------------------------------------------------------------
struct MapView {
    const uint8_t* base = nullptr;  // the 24-byte header
    uint32_t nb = 0, nk = 0, nv = 0;
    const uint8_t *buckets = nullptr, *keys = nullptr, *values = nullptr;
};
bool view_map(const void* m, MapView* v) {
    int32_t f[6];
    if (!m || !rd(reinterpret_cast<uintptr_t>(m), f, sizeof f)) return false;
    v->base = static_cast<const uint8_t*>(m);
    v->nb = static_cast<uint32_t>(f[1]), v->nk = static_cast<uint32_t>(f[3]), v->nv = static_cast<uint32_t>(f[5]);
    v->buckets = f[0] ? v->base + f[0] : nullptr;
    v->keys = f[2] ? v->base + 8 + f[2] : nullptr;
    v->values = f[4] ? v->base + 16 + f[4] : nullptr;
    return v->nb && (v->nb & (v->nb - 1)) == 0 && v->nk == v->nv && v->buckets && v->keys && v->values;
}

struct Merged {
    uint64_t gen = ~0ull;
    const void* src = nullptr;
    const uint8_t* map = nullptr;
    uint16_t index;
};
std::atomic<const Merged*> g_merged{nullptr};
std::mutex g_merge_mu;
std::atomic<const void*> g_game_map{nullptr};
std::atomic<uintptr_t> g_reader{0};

const uint8_t* build_merged(const MapView& src, const ContentSnap& cs, uint16_t index) {
    struct E {
        uint8_t key[16];
        uint8_t val[16];
    };
    std::vector<E> all;
    all.reserve(src.nk + cs.entries.size());
    std::unordered_map<HashK, size_t, HashKHash> pos;
    pos.reserve(cs.entries.size() * 2 + 1);
    for (auto& [h, off] : cs.entries) pos.emplace(h, SIZE_MAX);
    for (uint32_t i = 0; i < src.nk; ++i) {
        E e;
        std::memcpy(e.key, src.keys + i * 16ull, 16);
        std::memcpy(e.val, src.values + i * 16ull, 16);
        HashK hk;
        std::memcpy(&hk, e.key, 16);
        auto it = cs.entries.find(hk);
        if (it != cs.entries.end()) {  // an override of a game blob: point it at Kiln's container
            const uint64_t v = (it->second & 0xFFFFFFFFFFFFull) | static_cast<uint64_t>(index) << 48;
            std::memset(e.val, 0, 16);
            std::memcpy(e.val, &v, 8);
            pos[hk] = i;
        }
        all.push_back(e);
    }
    for (auto& [h, off] : cs.entries) {
        if (pos[h] != SIZE_MAX) continue;
        E e;
        std::memcpy(e.key, &h, 16);
        std::memset(e.val, 0, 16);
        const uint64_t v = (off & 0xFFFFFFFFFFFFull) | static_cast<uint64_t>(index) << 48;
        std::memcpy(e.val, &v, 8);
        all.push_back(e);
    }
    const uint32_t nb = src.nb, n = static_cast<uint32_t>(all.size());
    auto bucket_of = [&](const E& e) {
        uint32_t h0;
        std::memcpy(&h0, e.key + 4, 4);
        return h0 & (nb - 1);
    };
    std::vector<uint32_t> counts(nb, 0);
    for (const E& e : all) ++counts[bucket_of(e)];
    const size_t bytes = 24 + static_cast<size_t>(nb) * 8 + static_cast<size_t>(n) * 32;
    uint8_t* m = keep_alloc(bytes);
    if (!m) return nullptr;
    auto* bk = reinterpret_cast<uint32_t*>(m + 24);
    uint8_t* keys = m + 24 + static_cast<size_t>(nb) * 8;
    uint8_t* vals = keys + static_cast<size_t>(n) * 16;
    uint32_t first = 0;
    std::vector<uint32_t> fill(nb);
    for (uint32_t b = 0; b < nb; ++b) {
        bk[b * 2] = counts[b] ? first : 0;
        bk[b * 2 + 1] = counts[b];
        fill[b] = first;
        first += counts[b];
    }
    for (const E& e : all) {
        const uint32_t at = fill[bucket_of(e)]++;
        std::memcpy(keys + at * 16ull, e.key, 16);
        std::memcpy(vals + at * 16ull, e.val, 16);
    }
    int32_t hdr[6];
    hdr[0] = 24;
    hdr[1] = static_cast<int32_t>(nb);
    hdr[2] = static_cast<int32_t>(keys - (m + 8));
    hdr[3] = static_cast<int32_t>(n);
    hdr[4] = static_cast<int32_t>(vals - (m + 16));
    hdr[5] = static_cast<int32_t>(n);
    std::memcpy(m, hdr, sizeof hdr);
    return m;
}

// Checks that the game's map works the way Kiln reads it (bucket = hash0 & (n-1), contiguous bucket ranges).
bool verify_game_map(const MapView& v, std::string* why) {
    const uint32_t step = std::max<uint32_t>(1, v.nk / 64);
    for (uint32_t i = 0; i < v.nk; i += step) {
        uint32_t h0, first, cnt;
        std::memcpy(&h0, v.keys + i * 16ull + 4, 4);
        const uint32_t b = h0 & (v.nb - 1);
        std::memcpy(&first, v.buckets + b * 8ull, 4);
        std::memcpy(&cnt, v.buckets + b * 8ull + 4, 4);
        if (i < first || i >= first + cnt) {
            char buf[160];
            std::snprintf(buf, sizeof buf, "content map: key %u not in its bucket %u (%u+%u)", i, b, first, cnt);
            *why = buf;
            return false;
        }
    }
    return true;
}

// The first content index seen: the catalog's readiness (a generation step, kChangeReady), once.
void note_game_map(const void* game, uintptr_t reader) {
    if (!game) return;
    const void* none = nullptr;
    if (g_game_map.compare_exchange_strong(none, game)) {
        if (reader) g_reader.store(reader);
        catalog_changed(kChangeReady);
    }
}

void on_cmap_after(gf::assets::kfcContentMap::AfterEvent& ev) {
    if (tl_bypass_cmap || ev.cancelled()) return;
    const void* game = ev.result();
    const auto reader = reinterpret_cast<uintptr_t>(ev.reader);
    if (!g_game_map.load(std::memory_order_relaxed)) note_game_map(game, reader);
    ReadGuard g;
    const ContentSnap* cs = g_content.load(kEbrLoad);
    const uint16_t index = g_container_index.load();
    if (!cs || cs->entries.empty() || index == 0xFFFF) return;
    const Merged* m = g_merged.load(std::memory_order_acquire);
    if (m && m->index == index && m->gen == cs->gen && m->src == game) {
        if (g_container_index.load() == index) ev.set_result(m->map);
        return;
    }
    std::lock_guard lock(g_merge_mu);
    if (g_container_index.load() != index) return;
    m = g_merged.load(std::memory_order_acquire);
    cs = g_content.load(kEbrLoad);
    if (m && m->index == index && m->gen == cs->gen && m->src == game) {
        if (g_container_index.load() == index) ev.set_result(m->map);
        return;
    }
    MapView v;
    if (!view_map(game, &v)) return;
    const uint8_t* built = build_merged(v, *cs, index);
    if (!built || g_container_index.load() != index) return;
    auto* nm = new Merged{cs->gen, game, built, index};  // the old ones stay valid: a reader may still use them
    g_merged.store(nm, std::memory_order_release);
    LOGI("assets: content map rebuilt: %u game blobs + %zu Kiln entries (generation %llu)", v.nk, cs->entries.size(),
         static_cast<unsigned long long>(cs->gen));
    // Match both cache hits. Allocation and logging can outlive the queue.
    if (g_container_index.load() == index) ev.set_result(built);
}

// ---- content: the async IO queue and Kiln's container --------------------------------------------------------------
struct IoPath {
    const char* ptr;
    size_t len;
};
extern std::atomic<HANDLE> g_port;  // below: the IOCP Kiln's container joined (hk_CreateIoCompletionPort)
extern std::atomic<uint32_t> g_container_opens;  // below: the game's opens of Kiln's container hk_CreateFileW saw
// Below: Kiln's hooks back into the game's import slots that another DLL put Windows' own functions back into
// (iat_reassert.h). Run for the kfc queue just before the game makes it.
ImportCheck reassert_content_imports();
extern std::atomic<bool> g_disk_on;      // below: this start's disk container (hk_CreateFileW lets the game share it)
extern std::wstring g_disk_path;
extern std::atomic<HANDLE> g_disk_open;  // the game's open of it
// The verified game open is synchronous inside AsyncIoCreate. A parallel diagnostic open is unrelated.
std::mutex g_queue_mu;  // never held into game code or capability callbacks
thread_local bool g_disk_admitting = false;
struct IoCfg {
    IoPath* paths;
    uint64_t count;
};
std::string g_container_utf8;
std::vector<std::string> g_game_containers;

void on_io_create_override(gf::assets::asyncIoCreate::OverrideEvent& ev) {
    auto* cfg = static_cast<IoCfg*>(ev.cfg);
    // Only the resource service's queue lists the kfc containers (paths ending in _000.dat ...).
    bool kfc = false;
    if (cfg && cfg->paths && cfg->count > 0 && cfg->count < 4096 && !g_container_utf8.empty() && cfg->paths[0].ptr) {
        std::string first(cfg->paths[0].ptr, cfg->paths[0].len);
        kfc = first.size() > 8 && first.compare(first.size() - 8, 8, "_000.dat") == 0;
    }
    if (!kfc) {
        (void)ev.call_original();
        return;
    }
    // The game opens its containers, Kiln's among them, and looks up the I/O ring API inside the call below, through the
    // import slots Kiln hooked at boot. A DLL that put Windows' own functions back into them since then (Ultimate ASI
    // Loader, loaded before Kiln) gets Kiln's hooks back first; every way this queue is made below needs them.
    const ImportCheck imports = reassert_content_imports();
    const uint32_t opens_before = g_container_opens.load(std::memory_order_relaxed);
    std::vector<std::string> containers;
    for (uint64_t i = 0; i < cfg->count; ++i) {
        if (cfg->paths[i].ptr) containers.emplace_back(cfg->paths[i].ptr, cfg->paths[i].len);
        else containers.emplace_back();
    }
    // Nothing for Kiln to serve this start (ioring_hidden, decided here at the latest): the game's queue as the game makes it,
    // on the I/O ring where Windows has one. Kiln's container stays out (g_container_index 0xFFFF): no content map lists a
    // blob of Kiln's, so the game never asks for one.
    const bool hidden = ioring_hidden();
    // The disk container (assets.disk_container, "auto" or "disk"): the game keeps its ring and opens Kiln's own
    // file, which holds every blob the content map lists (store.cpp writes and reads each back first). hk_CreateFileW lets
    // the game's open share writing for that path only, so Kiln keeps adding blobs registered later.
    const std::string& disk_utf8 = ioring_disk_path();
    const bool disk = !disk_utf8.empty();
    auto* file = disk ? disk::active().load() : nullptr;
    bool append = hidden;
    {
        std::lock_guard lock(g_queue_mu);
        g_game_containers.swap(containers);
        if (file) {
            // A single process-wide map has no queue identity. Never publish a second index,
            // even if the first reader has closed or the first game call is still in flight.
            file->transition(disk::Queue::Opening);
            append = !file->refused();
            if (append) {
                g_disk_path = widen(disk_utf8);
                g_disk_on.store(true, std::memory_order_release);
            } else {
                g_container_index = 0xFFFF;
                g_disk_open.store(nullptr);
            }
        }
    }
    if (file && !append) {
        disk_report_queue();
        LOGW("assets: %s", disk::queue_reason(file->queue()));
        (void)ev.call_original();
        return;
    }
    if (!append) {
        (void)ev.call_original();
        LOGI("assets: async IO queue: %llu game container(s), Kiln's left out: nothing for Kiln to serve this start",
             static_cast<unsigned long long>(cfg->count));
        return;
    }
    const std::string& kiln_path = disk ? disk_utf8 : g_container_utf8;
    std::vector<IoPath> paths(cfg->paths, cfg->paths + cfg->count);
    paths.push_back({kiln_path.c_str(), kiln_path.size()});
    IoPath* const old_paths = cfg->paths;
    const uint64_t old_count = cfg->count;
    struct RestoreCfg {
        IoCfg* c;
        IoPath* paths;
        uint64_t count;
        void restore() noexcept {
            if (c) {
                c->paths = paths;
                c->count = count;
                c = nullptr;
            }
        }
        ~RestoreCfg() noexcept { restore(); }
    } restore_cfg{cfg, old_paths, old_count};
    cfg->paths = paths.data();
    cfg->count = paths.size();
    if (!disk) g_container_index = static_cast<uint16_t>(old_count);
    const KilnResult orig_rc = [&] {
        struct Admission {
            bool previous = g_disk_admitting;
            ~Admission() { g_disk_admitting = previous; }
        } scope;
        g_disk_admitting = disk;
        return ev.call_original();
    }();
    restore_cfg.restore();
    void* q = orig_rc == KILN_OK ? ev.result() : nullptr;
    if (file) {
        {
            std::lock_guard lock(g_queue_mu);
            file->transition(!q ? disk::Queue::Failed : !g_disk_open.load() ? disk::Queue::MissingReader : disk::Queue::Live);
            if (file->refused()) g_disk_open.store(nullptr);
            else g_container_index = static_cast<uint16_t>(old_count);
        }
        disk_report_queue();
        if (q && file->refused()) {
            LOGW("assets: %s", disk::queue_reason(file->queue()));
            return;
        }
    }
    if (!q) {
        // Retry downstream without Kiln's extra path, with the original archive list.
        if (!disk) g_container_index = 0xFFFF;
        LOGE("assets: the async IO queue refused Kiln's container; content blobs are off");
        const auto retry = gf::assets::asyncIoCreate::call_downstream(g_self, 0, ev.platform, ev.cfg);
        ev.set_result(retry.ok() ? retry.value : nullptr);
        return;
    }
    LOGI("assets: async IO queue %p: %llu game container(s) + Kiln's as #%u (%s%s)", q,
         static_cast<unsigned long long>(old_count), static_cast<unsigned>(old_count), kiln_path.c_str(), disk ? ", on disk" : "");
    if (disk || g_port.load()) return;
    // The game opens every container, Kiln's among them, through its CreateFileW import while it makes the queue (on the
    // ReadFile + IOCP queue and on the I/O ring alike). Kiln never saw one of this queue's opens: the import went past
    // Kiln's hook (another DLL's own function in the slot, which reassert_content_imports leaves alone), so nothing about
    // the I/O ring can be said, and the game reads Kiln's empty file itself.
    if (g_container_opens.load(std::memory_order_relaxed) == opens_before) {
        LOGW("assets: Kiln never saw the game open its container (%s) while the game made its async IO queue: another DLL "
             "(such as Ultimate ASI Loader) replaced Kiln's CreateFileW hook in the game's imports, so the blobs Kiln serves "
             "(mods' models, materials, VFX) cannot be read and mods' models stay invisible. Turn on \"Load after Kiln and "
             "ShroudForge\" for that DLL (the profile's Native and DLLs page) so it loads after Kiln and keeps Kiln's hooks.",
             kiln_path.c_str());
        return;
    }
    // The game's ReadFile + IOCP queue joins every container to its port while it makes the queue (the line above follows
    // "joined the IO completion port"). A queue that opened Kiln's container and joined none reads the containers some
    // other way (the I/O ring: ioring_gate.h), and Kiln answers none of those reads: every blob it serves reads as the end
    // of an empty file. The game looks the ring up through its GetProcAddress import: one put back over Kiln's hook (and
    // hooked again only just now) may have answered it.
    LOGW("assets: Kiln's container did not join the async IO queue's completion port: the game reads it another way (the "
         "Windows 11 I/O ring?), so the blobs Kiln serves (mods' models, materials, VFX) cannot be read; the game's "
         "--disable-ioring launch option makes it use the queue Kiln serves%s",
         imports.get_proc_address_put_back
             ? ". Kiln also found Windows' own GetProcAddress put back over its hook in the game's imports (likely Ultimate "
               "ASI Loader) and hooked it again only just before this queue: if the game looked up the I/O ring before "
               "then, turn on \"Load after Kiln and ShroudForge\" for that DLL"
             : "");
}

// IAT hooks: only the one file handle of Kiln's container is answered; everything else passes through.
using CreateFileWFn = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
using CreateIoCompletionPortFn = HANDLE(WINAPI*)(HANDLE, HANDLE, ULONG_PTR, DWORD);
using ReadFileFn = BOOL(WINAPI*)(HANDLE, LPVOID, DWORD, LPDWORD, LPOVERLAPPED);
using CloseHandleFn = BOOL(WINAPI*)(HANDLE);
using GetProcAddressFn = FARPROC(WINAPI*)(HMODULE, LPCSTR);
CreateFileWFn g_CreateFileW = nullptr;
CreateIoCompletionPortFn g_CreateIoCompletionPort = nullptr;
ReadFileFn g_ReadFile = nullptr;
CloseHandleFn g_CloseHandle = nullptr;
GetProcAddressFn g_GetProcAddress = nullptr;
// kernel32's own exports as Kiln looked them up itself (install_content_hooks): what an import slot holds when another
// DLL put Windows' function back over Kiln's hook (reassert_content_imports, iat_reassert.h).
CreateFileWFn g_sys_CreateFileW = nullptr;
CreateIoCompletionPortFn g_sys_CreateIoCompletionPort = nullptr;
ReadFileFn g_sys_ReadFile = nullptr;
CloseHandleFn g_sys_CloseHandle = nullptr;
GetProcAddressFn g_sys_GetProcAddress = nullptr;
std::atomic<uint32_t> g_ioring_refused{0};
bool g_close_hook = false;
bool g_ioring_gate = false;  // the GetProcAddress slot is hk_GetProcAddress's (install_content_hooks)
// The open of Kiln's container that joined the async IO queue's completion port: the only handle hk_ReadFile answers, until
// the game closes it. An open of the path that never joins (the game opens each container once before the queue, and
// closes it; client 27234833: flags 0x2000080) is never answered: its handle value goes back to Windows at the close.
std::atomic<HANDLE> g_file{nullptr};
std::atomic<HANDLE> g_port{nullptr};
std::atomic<ULONG_PTR> g_port_key{0};
std::atomic<uint64_t> g_reads{0}, g_read_bytes{0}, g_read_misses{0};

// The game's lookups of the I/O ring API (ioring_gate.h): not found while Kiln serves files this start (ioring_hidden, decided
// once), so its async IO takes the ReadFile + IOCP queue that Kiln's container is answered on. Otherwise, and for every
// other name and an ordinal, the import answers as it was.
FARPROC WINAPI hk_GetProcAddress(HMODULE module, LPCSTR name) {
    if (!ioring_api_name(name) || !ioring_hidden()) return g_GetProcAddress(module, name);
    if (g_ioring_refused.fetch_add(1, std::memory_order_relaxed) == 0)
        LOGI("assets: the game asked for the I/O ring API (%s): not found, so it reads its containers, Kiln's among them, "
             "through ReadFile and its completion port, as with its --disable-ioring launch option", name);
    SetLastError(ERROR_PROC_NOT_FOUND);
    return nullptr;
}

bool same_path(LPCWSTR a, const std::wstring& b) {
    if (!a || b.empty()) return false;
    const size_t n = wcslen(a);
    if (n != b.size()) return false;
    for (size_t i = 0; i < n; ++i) {
        wchar_t x = towlower(a[i]), y = towlower(b[i]);
        if (x == L'/') x = L'\\';
        if (y == L'/') y = L'\\';
        if (x != y) return false;
    }
    return true;
}

// Kiln's disk container (assets.disk_container; container_disk.h, container_disk_win.cpp): its path once this start's
// decision took it (g_disk_on set after g_disk_path, read in that order), and the game's open of it. Kiln never answers a
// read of it: the file holds the bytes, and the game reads it through its I/O ring.
std::atomic<bool> g_disk_on{false};
std::wstring g_disk_path;
std::atomic<HANDLE> g_disk_open{nullptr};
std::atomic<uint32_t> g_disk_opens{0};

// The game's open handles of Kiln's container that have not joined a completion port (yet): candidates, never answered.
constexpr size_t kOpenSlots = 8;
std::atomic<HANDLE> g_opened[kOpenSlots] = {};
// Every open of Kiln's container hk_CreateFileW saw. None while the game made its async IO queue: the game's CreateFileW
// import went past Kiln's hook (on_io_create_override says so).
std::atomic<uint32_t> g_container_opens{0};

// hk_CloseHandle runs this for every handle the game closes, on any thread: a plain read first, so a handle that is no
// candidate costs no locked write to the slots' shared cache line (a failed compare-exchange still takes the line).
bool take_opened(HANDLE h) {
    for (auto& s : g_opened) {
        if (s.load(std::memory_order_relaxed) != h) continue;
        HANDLE cur = h;
        if (s.compare_exchange_strong(cur, nullptr)) return true;
    }
    return false;
}

HANDLE WINAPI hk_CreateFileW(LPCWSTR name, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES sa, DWORD disp,
                             DWORD flags, HANDLE tmpl) {
    // The game's ring queue opens each container sharing reading only (client 27234833 0xf64d5b); Kiln's own handle of its
    // disk container writes, so the game's open of that one path also shares writing, or Windows refuses it (a sharing
    // violation). Every other file opens as the game asked.
    if (g_disk_on.load(std::memory_order_acquire) && same_path(name, g_disk_path)) {
        HANDLE d = g_CreateFileW(name, access, share | FILE_SHARE_WRITE, sa, disp, flags, tmpl);
        constexpr DWORD required = FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING;
        if (d && d != INVALID_HANDLE_VALUE && disp == OPEN_EXISTING && (flags & required) == required &&
            access == GENERIC_READ && g_disk_admitting) {
            bool admitted;
            {
                std::lock_guard lock(g_queue_mu);
                auto* file = disk::active().load();
                admitted = file && file->queue() == disk::Queue::Opening;
                if (admitted && g_disk_open.load()) {
                    file->transition(disk::Queue::Ambiguous);
                    g_disk_open.store(nullptr);
                    admitted = false;
                }
                if (admitted) g_disk_open.store(d);
            }
            if (admitted && g_disk_opens.fetch_add(1, std::memory_order_relaxed) == 0)
                LOGI("assets: the game opened Kiln's content file (handle %p, flags 0x%lx)", d, flags);
        }
        return d;
    }
    HANDLE h = g_CreateFileW(name, access, share, sa, disp, flags, tmpl);
    if (h && h != INVALID_HANDLE_VALUE && same_path(name, g_container_path)) {
        g_container_opens.fetch_add(1, std::memory_order_relaxed);
        bool kept = false;
        for (auto& s : g_opened) {
            HANDLE none = nullptr;
            if (s.compare_exchange_strong(none, h)) {
                kept = true;
                break;
            }
        }
        LOGI("assets: the game opened Kiln's container (handle %p, flags 0x%lx)%s", h, flags,
             kept ? "" : "; more opens than Kiln keeps: this one is not answered");
    }
    return h;
}

// Only an open of Kiln's container that joins a completion port is answered (the game's ReadFile + IOCP queue).
HANDLE WINAPI hk_CreateIoCompletionPort(HANDLE file, HANDLE port, ULONG_PTR key, DWORD threads) {
    HANDLE r = g_CreateIoCompletionPort(file, port, key, threads);
    if (file && file != INVALID_HANDLE_VALUE && r && take_opened(file)) {
        g_port.store(r, std::memory_order_release);
        g_port_key.store(key, std::memory_order_release);
        g_file.store(file, std::memory_order_release);
        LOGI("assets: Kiln's container joined the IO completion port %p (key %llu)", r, static_cast<unsigned long long>(key));
    }
    return r;
}

// A handle the game closes is forgotten before Windows can give its value to another object: a read of a later file that
// gets the same value is the game's, never Kiln's.
BOOL WINAPI hk_CloseHandle(HANDLE h) {
    if (h && h != INVALID_HANDLE_VALUE) {
        (void)take_opened(h);
        HANDLE cur = h;
        if (g_file.load(std::memory_order_relaxed) == h && g_file.compare_exchange_strong(cur, nullptr))
            LOGI("assets: the game closed Kiln's container (handle %p)", h);
        cur = h;
        if (g_port.load(std::memory_order_relaxed) == h) g_port.compare_exchange_strong(cur, nullptr);
        if (g_disk_open.load(std::memory_order_relaxed) == h) {
            bool withdrawn = false;
            {
                std::lock_guard lock(g_queue_mu);
                if (g_disk_open.load() == h) {
                    g_container_index = 0xFFFF;
                    g_disk_open.store(nullptr);
                    if (auto* file = disk::active().load()) {
                        file->transition(disk::Queue::Closed);
                        withdrawn = true;
                    }
                }
            }
            if (withdrawn) disk_report_queue();
        }
    }
    return g_CloseHandle(h);
}

// The parts of Kiln's container a read covers. Worked out under a ReadGuard, copied after it: the copy into the game's buffer runs under
// hk_ReadFile's __try, and a fault there must not leave a reader counted. The bytes outlive the guard: only admission to
// Kiln's content file frees a blob's copy, and then the game reads that file, not this container.
struct ReadPart {
    uint64_t at;
    const uint8_t* src;
    uint64_t n;
    SoundNote* note;  // a streamed sound's blob (assets.h)
};
bool plan_read(uint64_t off, uint64_t n, std::vector<ReadPart>* parts) {
    ReadGuard g;
    const ContentSnap* cs = g_content.load(std::memory_order_seq_cst);
    if (!cs) return false;
    const uint64_t end = off + n;
    auto it = std::upper_bound(cs->extents.begin(), cs->extents.end(), off,
                               [](uint64_t o, const Extent& e) { return o < e.offset; });
    if (it != cs->extents.begin()) --it;
    for (; it != cs->extents.end() && it->offset < end; ++it) {
        const uint64_t a = std::max(off, it->offset), b = std::min(end, it->offset + it->size);
        // no copy in memory: the content file has it, and then the game reads that file itself, not Kiln's container
        if (a < b && it->data) parts->push_back({a - off, it->data + (a - it->offset), b - a, it->note});
    }
    return true;
}

__declspec(noinline) void serve_read(uint64_t off, uint8_t* dst, uint64_t n) {
    std::vector<ReadPart> parts;
    const bool any = plan_read(off, n, &parts);
    std::memset(dst, 0, n);
    if (!any) return;
    for (const ReadPart& p : parts) std::memcpy(dst + p.at, p.src, p.n);
    for (const ReadPart& p : parts)
        if (p.note) sound_note_read(*p.note, p.n);
    if (parts.empty()) g_read_misses.fetch_add(1, std::memory_order_relaxed);
}

BOOL WINAPI hk_ReadFile(HANDLE h, LPVOID buf, DWORD n, LPDWORD done, LPOVERLAPPED ov) {
    if (!h || h != g_file.load(std::memory_order_relaxed)) return g_ReadFile(h, buf, n, done, ov);
    const uint64_t off = ov ? (static_cast<uint64_t>(ov->OffsetHigh) << 32 | ov->Offset) : 0;
    __try {
        serve_read(off, static_cast<uint8_t*>(buf), n);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        SetLastError(ERROR_INVALID_USER_BUFFER);
        return FALSE;
    }
    g_reads.fetch_add(1, std::memory_order_relaxed);
    g_read_bytes.fetch_add(n, std::memory_order_relaxed);
    if (done) *done = n;
    if (ov) {
        ov->Internal = 0;  // STATUS_SUCCESS
        ov->InternalHigh = n;
        HANDLE port = g_port.load();
        if (port) {
            // A handle bound to a completion port queues a packet even when the read completes at once: do the same.
            PostQueuedCompletionStatus(port, n, g_port_key.load(), ov);
        } else if (ov->hEvent) {
            SetEvent(ov->hEvent);
        }
    }
    return TRUE;
}

// Same technique as kiln.ui's input.cpp (patch_iat), in two steps so reassert_content_imports can read a slot before it
// writes one: find_iat_slot finds the game exe's import slot of dll!name (by name; ordinals are skipped), write_iat_slot
// writes it.
ULONGLONG* find_iat_slot(const char* dll, const char* name) {
    auto* base = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress) return nullptr;
    for (auto* imp = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress); imp->Name; ++imp) {
        if (_stricmp(reinterpret_cast<const char*>(base + imp->Name), dll) != 0) continue;
        auto* names =
            reinterpret_cast<IMAGE_THUNK_DATA64*>(base + (imp->OriginalFirstThunk ? imp->OriginalFirstThunk : imp->FirstThunk));
        auto* slots = reinterpret_cast<IMAGE_THUNK_DATA64*>(base + imp->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++slots) {
            if (IMAGE_SNAP_BY_ORDINAL64(names->u1.Ordinal)) continue;
            auto* ibn = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData);
            if (std::strcmp(reinterpret_cast<const char*>(ibn->Name), name) == 0) return &slots->u1.Function;
        }
    }
    return nullptr;
}

// What an import slot holds now (another thread or DLL may write it at any time: read once).
const void* read_iat_slot(const ULONGLONG* slot) {
    return reinterpret_cast<const void*>(*static_cast<const volatile ULONGLONG*>(slot));
}

// Writes `value` into an import slot; returns what it held, or nullptr when Windows refused the write.
void* write_iat_slot(ULONGLONG* slot, void* value) {
    DWORD old = 0;
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old)) return nullptr;
    void* prev = reinterpret_cast<void*>(*slot);
    *slot = reinterpret_cast<ULONGLONG>(value);
    VirtualProtect(slot, sizeof(void*), old, &old);
    return prev;
}

// Swaps one import slot of the game exe: what it held, or nullptr (no such slot, or not writable).
void* patch_iat(const char* dll, const char* name, void* hook) {
    ULONGLONG* slot = find_iat_slot(dll, name);
    return slot ? write_iat_slot(slot, hook) : nullptr;
}

// "<module>+0x<offset>" for an address in a loaded module (another DLL's hook), else the bare address. For kiln.log.
std::string where_is(const void* p) {
    char b[400];
    HMODULE m = nullptr;
    wchar_t path[MAX_PATH] = {};
    if (p && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                static_cast<LPCWSTR>(p), &m) &&
        m && GetModuleFileNameW(m, path, MAX_PATH)) {
        const wchar_t* file = path;
        for (const wchar_t* c = path; *c; ++c)
            if (*c == L'\\' || *c == L'/') file = c + 1;
        std::snprintf(b, sizeof b, "%s+0x%llx", narrow(file).c_str(),
                      static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(p) - reinterpret_cast<uintptr_t>(m)));
    } else {
        std::snprintf(b, sizeof b, "%p", p);
    }
    return b;
}

// One import slot Kiln hooked at boot, checked and hooked again when it was put back (iat_reassert.h reassert_slot).
template <class Fn>
void reassert_import(const char* name, Fn hook, Fn system_export, Fn* next, ImportCheck* out, std::string* put_back) {
    ULONGLONG* slot = system_export ? find_iat_slot("KERNEL32.dll", name) : nullptr;
    if (!slot) return;  // install_content_hooks found none either
    const void* value = read_iat_slot(slot);
    const SlotResult r = reassert_slot(value, hook, system_export, next, [slot](void* v) { return write_iat_slot(slot, v) != nullptr; });
    if (r.state == SlotState::Ours) return;
    if (r.state == SlotState::Foreign) {
        ++out->foreign;
        LOGW("assets: the game's %s import slot holds %s, neither Kiln's hook nor Windows' own function: another DLL hooked it. "
             "Kiln leaves it as it is (that DLL may call on to Kiln's hook; if it does not, the next lines say what broke)",
             name, where_is(value).c_str());
        return;
    }
    ++out->put_back;
    if (!r.written) ++out->failed;
    if (std::strcmp(name, "GetProcAddress") == 0) out->get_proc_address_put_back = true;
    *put_back += std::string(put_back->empty() ? "" : ", ") + name + (r.written ? "" : " (the slot refused Kiln's write)");
}

// The five import slots install_content_hooks hooked (CloseHandle and GetProcAddress where it found them), each checked
// once just before the game makes its kfc async IO queue (on_io_create_override), which opens the containers and looks
// up the I/O ring through them. Ultimate ASI Loader loaded before Kiln hooks some of these slots and later writes back
// what it saved there, Windows' own function, over Kiln's hook: put back, Kiln's hook goes in again (iat_reassert.h).
// Another DLL's function in a slot stays. One warning for what was put back, one per slot left to another DLL.
ImportCheck reassert_content_imports() {
    ImportCheck out;
    if (!g_content_on) return out;
    std::string put_back;
    reassert_import<CreateFileWFn>("CreateFileW", &hk_CreateFileW, g_sys_CreateFileW, &g_CreateFileW, &out, &put_back);
    reassert_import<CreateIoCompletionPortFn>("CreateIoCompletionPort", &hk_CreateIoCompletionPort, g_sys_CreateIoCompletionPort,
                                              &g_CreateIoCompletionPort, &out, &put_back);
    reassert_import<ReadFileFn>("ReadFile", &hk_ReadFile, g_sys_ReadFile, &g_ReadFile, &out, &put_back);
    if (g_close_hook)
        reassert_import<CloseHandleFn>("CloseHandle", &hk_CloseHandle, g_sys_CloseHandle, &g_CloseHandle, &out, &put_back);
    if (g_ioring_gate)
        reassert_import<GetProcAddressFn>("GetProcAddress", &hk_GetProcAddress, g_sys_GetProcAddress, &g_GetProcAddress, &out,
                                          &put_back);
    if (out.put_back)
        LOGW("assets: another DLL put Windows' own %s back into the game's imports over Kiln's hooks (likely Ultimate ASI "
             "Loader, loaded before Kiln); Kiln put its hooks back%s before the game made its async IO queue. Turning on "
             "\"Load after Kiln and ShroudForge\" for that DLL keeps Kiln's hooks in place from the start",
             put_back.c_str(), out.failed ? " where the slot let it" : "");
    return out;
}

// ---- UI icons ---------------------------------------------------------------------------------------------------
std::atomic<uintptr_t> g_ui_cache{0};
std::atomic<bool> g_room_warned{false};
std::atomic<uint64_t> g_populates{0};

struct PopulateCtx {
    void* cache = nullptr;
    bool was = false;
    uint64_t want = 0;
};
thread_local std::vector<PopulateCtx> tl_populate;

void on_populate_before(gf::assets::uiTexturePopulate::BeforeEvent& ev) {
    const auto cache = reinterpret_cast<uintptr_t>(ev.cache);
    if (g_ui_cache.exchange(cache) != cache) LOGI("assets: UI texture cache %p", reinterpret_cast<void*>(cache));
    auto* flag = reinterpret_cast<volatile uint8_t*>(cache + Y.populated);
    const uint64_t want = g_icon_want.load();
    if (*flag == 1 && want > g_icon_served.load()) {
        const uint64_t free_entries = *reinterpret_cast<volatile uint64_t*>(cache + Y.free_count);
        if (free_entries > 16) {
            *flag = 0;  // the game refills its key set from the (merged) UiTextureResource list right now
        } else if (!g_room_warned.exchange(true)) {
            LOGW("assets: the UI texture cache has only %llu free entries: new icons wait for the next start",
                 static_cast<unsigned long long>(free_entries));
        }
    }
    tl_populate.push_back(PopulateCtx{ev.cache, *flag != 0, want});
}

void on_populate_after(gf::assets::uiTexturePopulate::AfterEvent& ev) {
    if (tl_populate.empty() || tl_populate.back().cache != ev.cache) return;
    const PopulateCtx ctx = tl_populate.back();
    tl_populate.pop_back();
    if (ev.cancelled()) return;
    const auto cache = reinterpret_cast<uintptr_t>(ev.cache);
    auto* flag = reinterpret_cast<volatile uint8_t*>(cache + Y.populated);
    if (!ctx.was && *flag != 0) {
        g_populates.fetch_add(1);
        icons_after_populate(ctx.want);
    }
}

bool sym(const char* name, uintptr_t* out, std::string* why) {
    if (g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out) return true;
    *why += std::string(*why->c_str() ? ", " : "") + name;
    return false;
}
bool cst(const char* name, int64_t* out, std::string* why) {
    if (g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK) return true;
    *why += std::string(*why->c_str() ? ", " : "") + name;
    return false;
}
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

bool resolved_fn(bool ok, const char* name, std::string* why) {
    if (ok) return true;
    *why += std::string(*why->c_str() ? ", " : "") + name;
    return false;
}

bool read_original_bytes(uintptr_t addr, void* out, size_t size) {
    if (!addr) return false;
    const auto* hooks = static_cast<const KilnHooksApi*>(
        g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    if (hooks && hooks->header.size >= offsetof(KilnHooksApi, read_original) + sizeof(hooks->read_original) &&
        hooks->read_original && hooks->read_original(addr, out, size) == KILN_OK) {
        return true;
    }
    return rd(addr, out, size);
}

bool sub_install(gf::Subscription& dst, gf::Subscription sub, const char* what, std::string* why) {
    dst = std::move(sub);
    if (dst) return true;
    *why += std::string(*why->c_str() ? ", " : "") + "hook " + what;
    return false;
}

std::mutex g_res_hooks_mu;
// What the lazy resource hooks lack now (hooks_status_json "resourceHooks"): "" when every wanted hook is in. Literals.
std::atomic<const char*> g_res_hooks_note{""};
// Kiln switched a resource subscription off after a fault (kiln_gate_functions.h, "Faults": for good). The lazy hooks are
// then never subscribed or unsubscribed again, as when they were installed once at boot.
std::atomic<bool> g_res_faulted{false};

void on_res_sub_disabled(KilnHandle) {
    if (g_res_faulted.exchange(true, std::memory_order_acq_rel)) return;
    g_res_hooks_note.store("a resource hook faulted and Kiln switched it off until restart", std::memory_order_release);
    LOGW("assets: a resource hook faulted and was switched off; the resource hooks are left as they are until restart");
}

// Subscribes or drops one lazy hook. False when it is wanted and did not install.
template <class Make>
bool lazy_sub(gf::Subscription& dst, bool want, Make&& make, const char* note) {
    if (want && !dst) {
        dst = make();
        if (!dst) {
            if (g_res_hooks_note.exchange(note, std::memory_order_acq_rel) != note) LOGW("assets: %s", note);
            return false;
        }
    } else if (!want && dst) {
        dst.reset();
    }
    return true;
}

// Called by store.cpp after a store change moved the mask (outside its lock), and again at later store calls while it
// returns false (a hook that did not install is retried). The readers go in first: a synthetic handle is handed out
// (ResourceByKey) only while ResourceData and ResourceKeyOf answer for it.
bool sync_resource_hooks() {
    if (!g_res_on) return true;
    std::lock_guard lock(g_res_hooks_mu);
    if (g_res_faulted.load(std::memory_order_acquire)) return true;  // as it is (no retry)
    auto& s = subs();
    const uint8_t mask = g_res_hook_mask.load(std::memory_order_acquire);
    const bool want_new = (mask & kResHookNew) != 0;
    const bool want_data = (mask & (kResHookHandles | kResHookEverNew)) != 0;
    const bool want_key_of = (mask & kResHookEverNew) != 0;
    bool ok = lazy_sub(s.data_before, want_data, [] {
        return gf::assets::resourceData::before<&on_data_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceData", &on_res_sub_disabled);
    }, "lazy hook ResourceData failed to install: served resources are not read by the game (retried)");
    ok = lazy_sub(s.key_of_before, want_key_of, [] {
        return gf::assets::resourceKeyOf::before<&on_key_of_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceKeyOf", &on_res_sub_disabled);
    }, "lazy hook ResourceKeyOf failed to install: new resources are not handed out (retried)") && ok;
    const bool new_ok = want_new && s.data_before && s.key_of_before;
    ok = lazy_sub(s.by_key_before, new_ok, [] {
        return gf::assets::resourceByKey::before<&on_by_key_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceByKey", &on_res_sub_disabled);
    }, "lazy hook ResourceByKey failed to install: new resources are not handed out (retried)") && ok;
    ok = ok && new_ok == want_new;
    if (ok) g_res_hooks_note.store("", std::memory_order_release);
    return ok;
}

// A lazily subscribed function's link goes into its chain at boot, where its subscription was made before the hooks
// were lazy: kiln.hooks orders links of one priority by registration, so Kiln's place among other loaders' links on it
// stays. Its plan stays empty (the entry's fast path) until sync_resource_hooks subscribes.
bool prelink(gf::Subscription sub, const char* what, std::string* why) {
    if (!sub) {
        *why += std::string(*why->c_str() ? ", " : "") + "hook " + what;
        return false;
    }
    sub.reset();
    return true;
}

}  // namespace

// ---- calls for assets.cpp -------------------------------------------------------------------------------------------
uint32_t game_handle(uintptr_t S, const Key& k) {
    if (!g_res_on || !S) return 0;
    alignas(16) uint8_t key32[32] = {};
    std::memcpy(key32, &k, sizeof k);
    uint32_t out = 0;
    BoolGuard bypass(tl_bypass_by_key);
    if (!gf::assets::resourceByKey::call_downstream(g_self, 0, &out, reinterpret_cast<void*>(S), key32).ok()) return 0;
    return out;
}

bool game_data(uintptr_t S, uint32_t handle, DataSpan* out) {
    if (!g_res_on || !S || !handle) return false;
    BoolGuard bypass(tl_bypass_data);
    if (!gf::assets::resourceData::call_downstream(g_self, 0, out, reinterpret_cast<void*>(S), handle).ok()) return false;
    return out->data != nullptr;
}

bool game_type_list(uintptr_t S, uint32_t type, const uint8_t** keys, uint64_t* count) {
    if (!g_res_on || !S) return false;
    TypeList r{};
    BoolGuard bypass(tl_bypass_by_type);
    if (!gf::assets::resourcesByType::call_downstream(g_self, 0, &r, reinterpret_cast<void*>(S), type, nullptr).ok()) return false;
    *keys = r.keys;
    *count = r.count;
    return r.error == 0 && (r.keys || !r.count);
}

bool game_vfx_keys(uintptr_t S, std::vector<Key>* out) {
    const uint8_t* keys = nullptr;
    uint64_t count = 0;
    return game_type_list(S, kVfxType, &keys, &count) && copy_vfx_keys(keys, count, out);
}

bool game_key_of(uintptr_t S, uint32_t handle, Key* out) {
    if (!g_res_on || !S || !handle) return false;
    KeyOfResult r{};
    BoolGuard bypass(tl_bypass_key_of);
    if (!gf::assets::resourceKeyOf::call_downstream(g_self, 0, &r, reinterpret_cast<void*>(S), handle).ok()) return false;
    if (r.error) return false;
    std::memcpy(out, r.key, sizeof(Key));
    return true;
}

bool game_copy(void* out, const void* game, size_t n) { return rd(reinterpret_cast<uintptr_t>(game), out, n); }

bool game_blob_find(const HashK& h, GameBlob* out, bool lazy) {
    const void* m = g_game_map.load();
    if (!m && g_content_on && lazy) {
        // Not requested by the game yet: ask the accessor ourselves, with the reader ContentSubmit hands it
        // ([S + assets/svc.reader]).
        const uintptr_t S = g_S.load();
        uintptr_t reader = 0;
        if (S && g_kfc_reader > 0 && rd(S + static_cast<uintptr_t>(g_kfc_reader), &reader, sizeof reader) && reader) {
            BoolGuard bypass(tl_bypass_cmap);
            const auto res = gf::assets::kfcContentMap::call_downstream(g_self, 0, reinterpret_cast<void*>(reader));
            m = res.ok() ? res.value : nullptr;
            note_game_map(m, 0);
            m = g_game_map.load();
        }
    }
    MapView v;
    if (!view_map(m, &v)) return false;
    const uint32_t b = h.h0 & (v.nb - 1);
    uint32_t first, cnt;
    std::memcpy(&first, v.buckets + b * 8ull, 4);
    std::memcpy(&cnt, v.buckets + b * 8ull + 4, 4);
    for (uint32_t i = first; i < first + cnt && i < v.nk; ++i) {
        if (std::memcmp(v.keys + i * 16ull, &h, 16) != 0) continue;
        uint64_t val;
        std::memcpy(&val, v.values + i * 16ull, 8);
        out->offset = val & 0xFFFFFFFFFFFFull;
        out->container = static_cast<uint16_t>(val >> 48);
        return true;
    }
    return false;
}

GameIndex game_index_keys(std::vector<HashK>* out, size_t max_keys, uint64_t* total, std::string* why) {
    out->clear();
    *total = 0;
    if (!g_content_on) {
        *why = "the content hooks are off";
        return GameIndex::unsupported;
    }
    // Any-thread catalog queries only observe the index published by the game's content hook.
    // Do not run game_blob_find's lazy accessor on the caller's thread while loading may still own the reader.
    const void* m = g_game_map.load();
    if (!m) {
        *why = "the game has not opened its content index yet";
        return GameIndex::not_ready;
    }
    int32_t before[6], after[6];
    MapView v;
    if (!rd(reinterpret_cast<uintptr_t>(m), before, sizeof before) || !view_map(m, &v)) {
        *why = "the content index header is unreadable";
        return GameIndex::unreadable;
    }
    *total = v.nk;
    if (v.nk > max_keys) {
        *why = "the content index lists " + std::to_string(v.nk) + " blobs";
        return GameIndex::too_many;
    }
    // view_map only requires a power-of-two bucket count. A moved/corrupt header must not turn an any-thread
    // catalog query into an allocation of gigabytes before its guarded reads can refuse the map.
    if (uint64_t(v.nb) * 8 > (uint64_t(64) << 20)) {
        *why = "the content index bucket array exceeds 64 MiB";
        return GameIndex::unsupported;
    }
    // copies (the game's memory is read under a guard only), then the layout check on the copies
    std::vector<uint8_t> buckets(static_cast<size_t>(v.nb) * 8);
    out->resize(v.nk);
    if (!rd(reinterpret_cast<uintptr_t>(v.buckets), buckets.data(), buckets.size()) ||
        !rd(reinterpret_cast<uintptr_t>(v.keys), out->data(), out->size() * sizeof(HashK))) {
        out->clear();
        *why = "a read of the content index faulted";
        return GameIndex::unreadable;
    }
    if (!rd(reinterpret_cast<uintptr_t>(m), after, sizeof after) || std::memcmp(before, after, sizeof before) != 0) {
        out->clear();
        *why = "the content index changed while it was copied";
        return GameIndex::unreadable;
    }
    MapView copy = v;
    copy.buckets = buckets.data();
    copy.keys = reinterpret_cast<const uint8_t*>(out->data());
    if (!verify_game_map(copy, why)) {
        out->clear();
        return GameIndex::unsupported;
    }
    return GameIndex::ok;
}

std::string game_container_path(uint16_t index) {
    std::lock_guard lock(g_queue_mu);
    return index < g_game_containers.size() ? g_game_containers[index] : "";
}
uint32_t game_container_count() {
    std::lock_guard lock(g_queue_mu);
    return static_cast<uint32_t>(g_game_containers.size());
}

bool resources_on() { return g_res_on; }
// content_hooks_on: the content reader and IO queue are hooked; blobs may be registered now and are served once the
// game opens Kiln's container (during resource-system init, after on_ready). content_on: the container is live too.
bool content_hooks_on() { return g_content_on; }
bool disk_close_hook_on() { return g_close_hook; }
bool content_on() { return g_content_on && g_container_index != 0xFFFF && (g_file.load() || g_disk_open.load()); }
bool ui_on() { return g_ui_on; }

std::string hooks_status_json() {
    const uint16_t index = g_container_index.load();
    const bool disk_open = index != 0xFFFF && g_disk_open.load();
    char b[1024];
    std::snprintf(b, sizeof b,
                  "{\"resources\":%s,\"resourcesWhy\":\"%s\",\"content\":%s,\"contentWhy\":\"%s\",\"container\":%d,"
                  "\"containerOpen\":%s,\"port\":%s,\"reads\":%llu,\"readBytes\":%llu,\"readMisses\":%llu,"
                  "\"uiIcons\":%s,\"uiWhy\":\"%s\",\"uiCache\":%s,\"populates\":%llu,\"service\":\"%p\","
                  "\"resourceHooks\":\"%s\",\"ioRing\":\"%s\"%s}",
                  g_res_on ? "true" : "false", g_res_why.c_str(), g_content_on ? "true" : "false", g_content_why.c_str(),
                  index == 0xFFFF ? -1 : static_cast<int>(index), (g_file.load() || disk_open) ? "true" : "false",
                  g_port.load() ? "true" : "false", static_cast<unsigned long long>(g_reads.load()),
                  static_cast<unsigned long long>(g_read_bytes.load()), static_cast<unsigned long long>(g_read_misses.load()),
                  g_ui_on ? "true" : "false", g_ui_why.c_str(), g_ui_cache.load() ? "true" : "false",
                  static_cast<unsigned long long>(g_populates.load()), reinterpret_cast<void*>(g_S.load()),
                  g_res_hooks_note.load(std::memory_order_acquire),
                  ioring_decided() < 0 ? "undecided" : ioring_decided() ? "hidden" : "game",
                  !ioring_disk() ? "" : disk_open ? ",\"diskContainer\":true,\"diskOpen\":true"
                                                           : ",\"diskContainer\":true,\"diskOpen\":false");
    return b;
}

bool install_resource_hooks(std::string* why) {
    std::string& w = g_res_why;
    if (!feat("assets.resources")) {
        w = "feature assets.resources is off on this build";
        *why = w;
        check_resource_room(0);
        return false;
    }
    bool ok = resolved_fn(gf::assets::resourceInit::is_resolved(), "assets/ResourceInit", &w) &
              resolved_fn(gf::assets::resourceByKey::is_resolved(), "assets/ResourceByKey", &w) &
              resolved_fn(gf::assets::resourceData::is_resolved(), "assets/ResourceData", &w) &
              resolved_fn(gf::assets::resourceKeyOf::is_resolved(), "assets/ResourceKeyOf", &w) &
              resolved_fn(gf::assets::resourcesByType::is_resolved(), "assets/ResourcesByType", &w);
    if (ok) {
        auto& s = subs();
        // ResourceByKey / ResourceData / ResourceKeyOf are linked here and subscribed by sync_resource_hooks() once a
        // mod's override or addition is served (the game reads resources often). ResourcesByType (a cold enumeration
        // whose handler returns at once without new resources) and ResourceInit stay subscribed. Boot still finds a
        // hook that cannot install, as before the hooks were lazy.
        ok = prelink(gf::assets::resourceByKey::before<&on_by_key_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceByKey"), "ResourceByKey", &w) &&
             prelink(gf::assets::resourceData::before<&on_data_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceData"), "ResourceData", &w) &&
             prelink(gf::assets::resourceKeyOf::before<&on_key_of_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceKeyOf"), "ResourceKeyOf", &w) &&
             sub_install(s.by_type_after, gf::assets::resourcesByType::after<&on_by_type_after>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourcesByType", &on_res_sub_disabled), "ResourcesByType", &w) &&
             sub_install(s.init_after, gf::assets::resourceInit::after<&on_init_after>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceInit"), "ResourceInit", &w);
        if (!ok) {
            s.by_type_after.reset();
            s.init_after.reset();
        }
    }
    if (ok) {
        std::string no;
        if (!feat("assets.resource_room") || !cst("assets/init.area", &g_init_area, &no) || !cst("assets/init.kfc", &g_init_kfc, &no)) g_init_area = 0;
        auto& before = subs().init_before;
        before = gf::assets::resourceInit::before<&on_init_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/ResourceInit.before");
    }
    if (!ok || !subs().init_before) check_resource_room(0);
    g_res_on = ok;
    if (ok) {
        set_res_hooks_sync(&sync_resource_hooks);
        sync_resource_hooks();
    }
    *why = w;
    return ok;
}

bool install_content_hooks(std::string* why) {
    std::string& w = g_content_why;
    if (!g_res_on) {
        w = "needs assets.resources";
        *why = w;
        return false;
    }
    if (!feat("assets.content")) {
        w = "feature assets.content is off on this build";
        *why = w;
        return false;
    }
    bool ok = sym("assets/ContentSubmit", &Y.submit, &w) &
              resolved_fn(gf::assets::kfcContentMap::is_resolved(), "assets/KfcContentMap", &w) &
              resolved_fn(gf::assets::asyncIoCreate::is_resolved(), "assets/AsyncIoCreate", &w);
    if (ok) {
        // KfcContentMap must be the accessor Kiln reads: mov rax,[rcx+hdr]; add rax,map; ret
        uint8_t b[9] = {};
        const uintptr_t cmap_addr = gf::assets::kfcContentMap::address();
        ok = read_original_bytes(cmap_addr, b, sizeof b) && b[0] == 0x48 && b[1] == 0x8B && b[2] == 0x41 && b[4] == 0x48 && b[5] == 0x83 &&
             b[6] == 0xC0 && b[8] == 0xC3;
        if (ok) {
            g_kfc_header = b[3], g_kfc_cmap = b[7];
        } else {
            w = "KfcContentMap is not the expected accessor";
        }
    }
    if (ok) {
        // the reader ContentSubmit hands KfcContentMap: [S + assets/svc.reader] (+8 on every build so far), the slot
        // game_blob_find asks the accessor through before the game did (since 0.2.0-dev.32.16; it was a +8 in kiln-assets)
        int64_t reader = 0;
        ok = cst("assets/svc.reader", &reader, &w) && reader > 0 && reader < 128 && reader % 8 == 0;
        if (ok)
            g_kfc_reader = reader;
        else if (w.empty())
            w = "assets/svc.reader is no slot of the resource service on this build";
    }
    if (ok) {
        // Kiln's container: an empty file the IO queue opens like the game's own empty containers.
        const std::string dir = api_path(KILN_PATH_DATA) + "\\assets";
        CreateDirectoryW(widen(dir).c_str(), nullptr);
        g_container_utf8 = dir + "\\kiln-content.dat";
        g_container_path = widen(g_container_utf8);
        HANDLE f = CreateFileW(g_container_path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                               FILE_ATTRIBUTE_NORMAL, nullptr);
        if (f == INVALID_HANDLE_VALUE) {
            w = "cannot create " + g_container_utf8;
            ok = false;
        } else {
            CloseHandle(f);
        }
    }
    if (ok) {
        HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
        g_CreateFileW = g_sys_CreateFileW = reinterpret_cast<CreateFileWFn>(GetProcAddress(k32, "CreateFileW"));
        g_CreateIoCompletionPort = g_sys_CreateIoCompletionPort =
            reinterpret_cast<CreateIoCompletionPortFn>(GetProcAddress(k32, "CreateIoCompletionPort"));
        g_ReadFile = g_sys_ReadFile = reinterpret_cast<ReadFileFn>(GetProcAddress(k32, "ReadFile"));
        void* a = patch_iat("KERNEL32.dll", "CreateFileW", reinterpret_cast<void*>(&hk_CreateFileW));
        void* b = patch_iat("KERNEL32.dll", "CreateIoCompletionPort", reinterpret_cast<void*>(&hk_CreateIoCompletionPort));
        void* c = patch_iat("KERNEL32.dll", "ReadFile", reinterpret_cast<void*>(&hk_ReadFile));
        if (a) g_CreateFileW = reinterpret_cast<CreateFileWFn>(a);
        if (b) g_CreateIoCompletionPort = reinterpret_cast<CreateIoCompletionPortFn>(b);
        if (c) g_ReadFile = reinterpret_cast<ReadFileFn>(c);
        ok = a && b && c && g_CreateFileW && g_CreateIoCompletionPort && g_ReadFile;
        if (!ok) w = "import slots CreateFileW / CreateIoCompletionPort / ReadFile not found";
    }
    if (ok) {
        // So a closed container handle is forgotten before its value is reused (hk_CloseHandle). Without this slot Kiln
        // still answers only the handle that joined the port.
        g_CloseHandle = g_sys_CloseHandle =
            reinterpret_cast<CloseHandleFn>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "CloseHandle"));
        void* e = g_CloseHandle ? patch_iat("KERNEL32.dll", "CloseHandle", reinterpret_cast<void*>(&hk_CloseHandle)) : nullptr;
        g_close_hook = e != nullptr;
        if (e)
            g_CloseHandle = reinterpret_cast<CloseHandleFn>(e);
        else
            LOGW("assets: the game's CloseHandle import slot was not found: a closed handle of Kiln's container stays known");
    }
    if (ok) {
        auto& s = subs();
        ok = sub_install(s.cmap_after, gf::assets::kfcContentMap::after<&on_cmap_after>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/KfcContentMap"), "KfcContentMap", &w) &&
             sub_install(s.io_create_override, gf::assets::asyncIoCreate::override_fn<&on_io_create_override>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/AsyncIoCreate"), "AsyncIoCreate", &w);
        if (!ok) {
            s.io_create_override.reset();
            s.cmap_after.reset();
        }
    }
    // Only once Kiln serves its container (every hook above is in; a start whose content path is off keeps the game's I/O
    // ring), and before the game makes its async IO (GameFramework "AsyncIo", which runs after Kiln's boot): its I/O ring
    // lookups fail, so it reads through the three imports above (KR-KZRX). Without this slot the content path still runs;
    // Windows 11 then reads Kiln's container through the ring, which hk_io_create says.
    if (ok) {
        g_GetProcAddress = g_sys_GetProcAddress =
            reinterpret_cast<GetProcAddressFn>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "GetProcAddress"));
        void* d = g_GetProcAddress ? patch_iat("KERNEL32.dll", "GetProcAddress", reinterpret_cast<void*>(&hk_GetProcAddress)) : nullptr;
        if (d) {
            g_GetProcAddress = reinterpret_cast<GetProcAddressFn>(d);
            g_ioring_gate = true;
        } else {
            LOGW("assets: the game's GetProcAddress import slot was not found: on Windows 11 the game may read Kiln's "
                 "container through the I/O ring, where Kiln cannot answer it");
        }
    }
    g_content_on = ok;
    *why = w;
    return ok;
}

bool ioring_gate_on() { return g_ioring_gate; }

bool content_reads_visible() { return g_file.load(std::memory_order_acquire) != nullptr; }

bool verify_content_map(std::string* why) {
    GameBlob tmp;
    (void)game_blob_find(HashK{}, &tmp);  // fetches the map
    MapView v;
    if (!view_map(g_game_map.load(), &v)) {
        *why = "content map unreadable";
        return false;
    }
    return verify_game_map(v, why);
}

bool install_ui_hooks(std::string* why) {
    std::string& w = g_ui_why;
    if (!g_client) {
        w = "dedicated server: no UI";
        *why = w;
        return false;
    }
    if (!g_res_on || !feat("assets.ui_icons")) {
        w = g_res_on ? "feature assets.ui_icons is off on this build" : "needs assets.resources";
        *why = w;
        return false;
    }
    bool ok = resolved_fn(gf::assets::uiTexturePopulate::is_resolved(), "assets/UiTexturePopulate", &w) &
              cst("assets/uitex.populated", &Y.populated, &w) &
              cst("assets/uitex.free_count", &Y.free_count, &w) & cst("assets/uitex.map", &Y.uitex_map, &w);
    if (ok) {
        auto& s = subs();
        ok = sub_install(s.populate_after, gf::assets::uiTexturePopulate::after<&on_populate_after>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/UiTexturePopulate.after"), "UiTexturePopulate", &w) &&
             sub_install(s.populate_before, gf::assets::uiTexturePopulate::before<&on_populate_before>(g_self, 0, KILN_GF_SUB_NO_CALLER, "assets/UiTexturePopulate.before"), "UiTexturePopulate", &w);
        if (!ok) {
            s.populate_before.reset();
            s.populate_after.reset();
        }
    }
    g_ui_on = ok;
    *why = w;
    return ok;
}

}  // namespace ka
