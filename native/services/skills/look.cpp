// SPDX-License-Identifier: MIT
// gate: binder localUi (the SKILLS page's look on the client: the UI bundle's classHints header pointed at Kiln's copy of
// the spec labels, a node's class glow and hover-card colours swapped for its own around its draw, a checked tap at
// skills/TreePageLinkStyle redirecting incoming link draws to a thread-local style copy, and a checked tap at
// skills/TreePageDescriptionTag selecting prepared level-scaled description tags; kiln#283, kiln#289)
// gate: raw-function hooks three internal SKILLS-page UI helpers (skills/ClassHints, skills/TreePageDrawNodeVisual,
// skills/TreePageDrawTooltip) and reads preview/UiContext and skills/TreeCanvasW / TreeCanvasH / TreeCanvasHalf (not public
// kiln.gate.functions; every address and layout constant is instruction-captured per build in
// sigdb/symbols/client.d/skills-look.json)
//
// kiln.skills look (kiln#283), the game side: the hooks, game memory under SEH, near memory for the labels' copy and the
// capability rows. The checked link-style tap supplies a temporary copy to the SKILLS renderer.
//
//   skills.labels       The page's only reader of classHints (skills/ClassHints, once a frame while the page is open)
//                       is linked: before it runs, when the mods' labels or the game's rows changed, Kiln writes the
//                       game's rows as the mods changed them, then the mods' own, into near memory and points the
//                       bundle's classHints header (self-relative offset, count) at that copy for the draw only.
//                       The hook restores it before returning so shutdown never needs to touch game memory.
//   skills.node_colors  skills/TreePageDrawNodeVisual (a node's frame, icon and glow) and skills/TreePageDrawTooltip (the
//                       hover card) pick colours by the class of the node's page record. Around a call for a node with a
//                       colour, the class's glow pair (16 bytes) or key colour (8 bytes) in the bundle holds the node's
//                       colour, and the game's comes back right after (the UI thread: nothing else reads them meanwhile).
//   skills.link_colors  At the call to DrawLinkStyle, redirect the selected style to a thread-local copy with the
//                       destination node's link colour. No bundle write, including when only this row is enabled.
//   skills.tooltip_values  At the description lookup call inside TreePageDescription, swap EDX to the prepared tag for
//                       the node's current level. No bundle or page write.
// The bundle's few bytes Kiln writes (one page) are made writable once if the game loaded them plain read-only (private
// PAGE_READONLY); any other protection turns the row off.
#include "look.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <set>

#include "../content/nearwin.h"
#include "look_near.h"
#include "kiln_hook.hpp"
#include "game_functions/skills.g.h"
#include "services/kiln_caps.h"

namespace kiln::skills::look {
namespace {

constexpr const char* kLabels = "skills.labels";
constexpr const char* kColors = "skills.node_colors";
constexpr const char* kLinks = "skills.link_colors";
constexpr const char* kDescriptions = "skills.tooltip_values";
using LinkTap = kiln::gate::functions::skills::treePageDrawLink::tap_linkStyle;
using DescriptionTap = kiln::gate::functions::skills::treePageDescription::tap_descriptionTag;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

// Every number from sigdb (client.d/skills-look.json; shared ones from skills-page.json and character-preview.json).
struct Layout {
    int64_t bundle = -1;                       // preview/ui.bundle: the UI context -> the UI bundle
    int64_t hints = -1, hints_count = -1;      // skills/ui.class_hints(_count): the BlobArray header
    int64_t ring = -1;                         // skills/ui.ring_radius
    HintLayout hint;                           // skills/hint.*
    int64_t key[4] = {-1, -1, -1, -1};         // skills/ui.key_warrior / _mage / _ranger / _neutral (by class)
    int64_t glow[4] = {-1, -1, -1, -1};        // skills/ui.glow_warrior / _mage / _ranger / _neutral (by class)
    int64_t glow_size = -1, color_size = -1;   // skills/ui.glow_size, skills/ui.color_size
    int64_t entry_record = -1, entry_id = -1;  // skills/page.entry_record, skills/page.entry_id
    int64_t rec_class = -1;                    // skills/page.rec_class
    LinkLayout link;
    tooltip::Layout description;
} L;
uintptr_t g_ui_context = 0, g_canvas_w = 0, g_canvas_h = 0, g_canvas_half = 0;

kiln::RawHook g_hk_hints;
kiln::RawHook g_hk_visual;
kiln::RawHook g_hk_tooltip;
std::atomic<bool> g_labels_hooked{false}, g_colors_hooked{false};
std::atomic<bool> g_labels_on{false}, g_colors_on{false};
LinkTapState g_links_state;
LinkTapState g_descriptions_state;

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

void lower(const char* feature, uint32_t reason, const char* why) {
    const auto* caps =
        static_cast<const KilnCapsApi*>(g_api ? g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && caps->report) caps->report(g_owner, str(feature), KILN_CAP_UNAVAILABLE, reason, str(why));
}

bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T>
bool rd(uintptr_t at, T* out) {
    return at && seh_copy(out, reinterpret_cast<const void*>(at), sizeof(T));
}
bool rdn(uintptr_t at, void* out, size_t n) { return at && seh_copy(out, reinterpret_cast<const void*>(at), n); }
bool wrn(uintptr_t at, const void* src, size_t n) { return at && seh_copy(reinterpret_cast<void*>(at), src, n); }

// The UI bundle as the page reads it: *(*UiContext + bundle).
uintptr_t current_bundle() {
    uintptr_t ctx = 0, bundle = 0;
    if (!rd(g_ui_context, &ctx) || !ctx || !rd(ctx + static_cast<uintptr_t>(L.bundle), &bundle)) return 0;
    return bundle;
}

void turn_off(const char* feature, std::atomic<bool>& on, uint32_t reason, const char* what) {
    if (!on.exchange(false)) return;
    const std::string why = disabled_message(feature, what);
    logf(KILN_LOG_WARN, "skills: %s", why.c_str());
    lower(feature, reason, why.c_str());
}

void disable_links(const char* what) {
    if (!g_links_state.disable()) return;
    const std::string why = disabled_message(kLinks, what);
    logf(KILN_LOG_WARN, "skills: %s", why.c_str());
    lower(kLinks, KILN_CAP_REASON_FAULTED, why.c_str());
}

void disable_descriptions(const char* what) {
    if (!g_descriptions_state.disable()) return;
    const std::string why = disabled_message(kDescriptions, what, "level-scaled descriptions stay at level one");
    logf(KILN_LOG_WARN, "skills: %s", why.c_str());
    lower(kDescriptions, KILN_CAP_REASON_FAULTED, why.c_str());
}

// ---- the bundle's bytes Kiln writes: made writable once per bundle ----

// Writable as it is: a read-write protection without PAGE_GUARD (a guard page faults on the first touch). PAGE_NOCACHE and
// PAGE_WRITECOMBINE do not stop a write.
bool writable(DWORD p) {
    if (p & PAGE_GUARD) return false;
    p &= 0xff;
    return p == PAGE_READWRITE || p == PAGE_EXECUTE_READWRITE || p == PAGE_WRITECOPY || p == PAGE_EXECUTE_WRITECOPY;
}

// Every page of [lo, hi) committed and writable; a plain read-only private page (PAGE_READONLY with no modifier, how the
// game keeps loaded resources) is made read-write (only the pages holding Kiln's bytes). Any other protection (a guard,
// no-access, execute, a mapped or image page) is left alone: false with `why`, and the caller turns its row off.
bool make_writable(uintptr_t lo, uintptr_t hi, const char** why) {
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const uintptr_t page = si.dwPageSize ? si.dwPageSize : 4096;  // kiln-game-value: not a game value: the OS page size
    for (uintptr_t p = lo & ~(page - 1); p < hi;) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<void*>(p), &mbi, sizeof mbi) || mbi.State != MEM_COMMIT)
            return *why = "the UI bundle's memory is not committed", false;
        const uintptr_t end = std::min<uintptr_t>(reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize, (hi + page - 1) & ~(page - 1));
        if (!writable(mbi.Protect)) {
            DWORD old = 0;
            if (mbi.Protect != PAGE_READONLY || mbi.Type != MEM_PRIVATE ||
                !VirtualProtect(reinterpret_cast<void*>(p), end - p, PAGE_READWRITE, &old))
                return *why = "the UI bundle's memory is not writable", false;
            logf(KILN_LOG_INFO, "skills: the SKILLS page's look fields: %zu bytes of the UI bundle at %p made writable (were PAGE_READONLY)",
                 static_cast<size_t>(end - p), reinterpret_cast<void*>(p));
        }
        p = end;
    }
    return true;
}

std::mutex g_prep_mu;
uintptr_t g_prepared[2] = {};  // per feature (0 labels, 1 colours): the bundle made ready

bool prepare(int feature, uintptr_t bundle) {
    std::lock_guard lock(g_prep_mu);
    if (g_prepared[feature] == bundle) return true;
    int64_t lo = INT64_MAX, hi = 0;
    auto span = [&](int64_t at, int64_t n) { lo = std::min(lo, at), hi = std::max(hi, at + n); };
    if (feature == 0) {
        span(L.hints, 8);
    } else {
        for (int c = 0; c < 4; ++c) span(L.glow[c], L.glow_size), span(L.key[c], L.color_size);
    }
    const char* why = nullptr;
    if (!make_writable(bundle + static_cast<uintptr_t>(lo), bundle + static_cast<uintptr_t>(hi), &why)) {
        turn_off(feature == 0 ? kLabels : kColors, feature == 0 ? g_labels_on : g_colors_on, KILN_CAP_REASON_FAULTED, why);
        return false;
    }
    g_prepared[feature] = bundle;
    return true;
}

// The next prepare() of `feature` checks the pages again (another bundle, or the game put its own header back: the memory
// may be new).
void unprepare(int feature) {
    std::lock_guard lock(g_prep_mu);
    g_prepared[feature] = 0;
}

// ---- labels ----

std::mutex g_mu;  // the definitions, the colours and the label state below
std::shared_ptr<const std::vector<LabelDef>> g_label_defs;
uint64_t g_label_gen = 1;
std::atomic<bool> g_labels_active{false};  // definitions exist, or a draw is using the copy

// Dedicated lightweight near-memory allocator for skills.labels, reserved at boot (kiln#328) so the client's
// FbUiBundle stays within signed 32-bit offset reach even after the game and kiln.content fill surrounding VA space.
LabelMemory& label_memory() {
    static kc::nearmem::WinSpace space;
    static LabelMemory memory(space, [](int level, const std::string& text) {
        logf(level ? KILN_LOG_WARN : KILN_LOG_INFO, "skills: %s", text.c_str());
    }, [](uintptr_t base) { VirtualFree(reinterpret_cast<void*>(base), 0, MEM_RELEASE); });
    return memory;
}

struct LabelState {
    uintptr_t bundle = 0, header = 0;
    uint64_t orig = 0;        // the game's header: offset (low half), count (high half)
    uint64_t ours = 0;        // the header Kiln wrote
    bool redirected = false;
    unsigned draws = 0;
    uint64_t gen = 0;         // the definitions it was built from (0: none yet)
    UiColor keys[4];          // the class key colours read at that build (the hover-card swap never runs then)
    uintptr_t buf = 0;
    size_t cap = 0;           // rows the buffer holds
    std::vector<Drawn> drawn;
    Geometry geo;
    std::set<std::string> told;  // problems logged
} g_ls;

void boot_label_memory() {
    std::lock_guard lock(g_mu);
    if (g_ls.redirected) return;  // a previous instance has not retired its last reader
    label_memory().boot();
    g_labels_hooked = true;
}

void reset_labels_locked() {
    g_labels_active = false;
    g_ls = LabelState{};
    unprepare(0);
    label_memory().reset();
}

constexpr uint32_t kMaxHints = 4096;  // kiln-game-value: not a game value: Kiln's bound on a sane row count

// The game's rows behind header value `hv` at `header`, the page's geometry and the key colours. False: unreadable.
bool read_game(uintptr_t bundle, uintptr_t header, uint64_t hv, std::vector<uint8_t>* rows, std::vector<Hint>* game, Geometry* geo,
               UiColor keys[4]) {
    const int32_t off = static_cast<int32_t>(static_cast<uint32_t>(hv));
    const uint32_t n = static_cast<uint32_t>(hv >> 32);
    if (n > kMaxHints) return false;
    rows->assign(static_cast<size_t>(n) * static_cast<size_t>(L.hint.size), 0);
    if (n && (!off || !rdn(header + static_cast<intptr_t>(off), rows->data(), rows->size()))) return false;
    game->clear();
    for (uint32_t i = 0; i < n; ++i) game->push_back(read_hint(rows->data() + static_cast<size_t>(i) * L.hint.size, L.hint));
    float w = 0, h = 0, half = 0, ring = 0;
    if (!rd(g_canvas_w, &w) || !rd(g_canvas_h, &h) || !rd(g_canvas_half, &half) || !rd(bundle + static_cast<uintptr_t>(L.ring), &ring) ||
        !std::isfinite(w * half) || !std::isfinite(h * half) || !std::isfinite(ring))
        return false;
    *geo = Geometry{w * half, h * half, ring};
    for (int c = 0; c < 4; ++c) {
        uint8_t b[8];
        if (!rdn(bundle + static_cast<uintptr_t>(L.key[c]), b, sizeof b)) return false;
        std::memcpy(&keys[c].value, b, 4);
        std::memcpy(&keys[c].intensity, b + 4, 4);
    }
    return true;
}

std::vector<const LabelDef*> defs_of(const std::shared_ptr<const std::vector<LabelDef>>& d) {
    std::vector<const LabelDef*> out;
    if (d)
        for (const LabelDef& x : *d) out.push_back(&x);
    return out;
}

void labels_fault_locked(const char* what) {
    turn_off(kLabels, g_labels_on, KILN_CAP_REASON_FAULTED, what);
}

void redirect_locked() {
    if (!g_ls.ours) return;  // unchanged rows
    if (!wrn(g_ls.header, &g_ls.ours, 8)) return labels_fault_locked("the labels' header could not be written");
    g_ls.redirected = true;
}

// Another draw hook can narrow the displayed range. A count change or a slice of our rows still
// references our allocation, while a replacement pointing elsewhere must be left alone.
bool points_into_copy_locked(uint64_t header_value) {
    const int64_t offset = static_cast<int32_t>(header_value);
    const int64_t delta = offset - static_cast<int32_t>(g_ls.ours);
    return delta >= 0 && static_cast<size_t>(delta) < g_ls.cap * static_cast<size_t>(L.hint.size);
}

// Before the page's labels draw (the UI thread; g_mu held).
void labels_frame_locked() {
    LabelState& s = g_ls;
    const uintptr_t bundle = current_bundle();
    if (!bundle) return;
    const uintptr_t header = bundle + static_cast<uintptr_t>(L.hints);
    uint64_t now = 0;
    if (!rd(header, &now)) return labels_fault_locked("the labels' header could not be read");
    if (bundle != s.bundle || now != s.orig) {  // another bundle, or the header is someone else's now
        const uintptr_t buf = label_offset_in_reach(header, s.buf) ? s.buf : 0;
        const size_t cap = buf ? s.cap : 0;
        s = LabelState{};
        s.bundle = bundle, s.header = header, s.orig = now, s.buf = buf, s.cap = cap;
        unprepare(0);
    }
    if (s.gen == g_label_gen) return redirect_locked();  // reuse the prepared rows
    if (!prepare(0, bundle)) return;
    std::vector<uint8_t> rows;
    std::vector<Hint> game;
    Geometry geo;
    UiColor keys[4];
    if (!read_game(bundle, header, s.orig, &rows, &game, &geo, keys)) return labels_fault_locked("the game's labels could not be read");
    const Outcome o = build_labels(game, defs_of(g_label_defs), geo, keys);
    for (const std::string& p : o.problems)
        if (s.told.insert(p).second) logf(KILN_LOG_WARN, "skills: %s", p.c_str());
    s.gen = g_label_gen, s.drawn = o.drawn, s.geo = geo;
    std::copy(keys, keys + 4, s.keys);
    if (!o.changed) {
        s.ours = 0;
        return;
    }
    const size_t n = o.drawn.size(), size = static_cast<size_t>(L.hint.size);
    if (s.cap < n || !s.buf) {
        size_t cap = 0;
        const uintptr_t b = label_memory().alloc_rows(header, n, size, &cap);
        if (!b) return labels_fault_locked(kNoNearMemoryReason);
        s.buf = b, s.cap = cap;
    }
    std::vector<uint8_t> copy(n * size, 0);
    size_t gi = 0;
    for (size_t i = 0; i < n; ++i) {
        uint8_t* row = copy.data() + i * size;
        if (o.drawn[i].game) {  // a game row: its bytes first (what Kiln does not know stays)
            while (gi < game.size() && game[gi].tag() != o.drawn[i].game_tag) ++gi;
            if (gi < game.size()) std::memcpy(row, rows.data() + gi++ * size, size);  // each game row once, in order
        }
        write_hint(row, L.hint, o.drawn[i].hint);
    }
    if (!copy.empty()) std::memcpy(reinterpret_cast<void*>(s.buf), copy.data(), copy.size());
    int32_t rel = 0;
    if (!label_offset_in_reach(header, s.buf, &rel)) return labels_fault_locked(kNoNearMemoryReason);
    // the header the page reads: the copy's offset from the header itself, then the count (the BlobArray's own form)
    s.ours = static_cast<uint64_t>(static_cast<uint32_t>(rel)) | static_cast<uint64_t>(n) << 32;
    redirect_locked();
}

// Keep the reservation alive across the continuation without holding g_mu over game code. Nested draws
// share the published rows. An exit racing the draw closes admission and leaves cleanup to the last reader.
struct LabelDraw {
    bool reading = false;
    LabelDraw() {
        if (!g_labels_active.load(std::memory_order_acquire)) return;
        std::lock_guard lock(g_mu);
        if (!g_ls.redirected && g_labels_on && g_labels_active) labels_frame_locked();
        if (g_ls.redirected) ++g_ls.draws, reading = true;
    }
    ~LabelDraw() {
        if (!reading) return;
        std::lock_guard lock(g_mu);
        if (--g_ls.draws) return;
        uint64_t now = 0;
        if (!rd(g_ls.header, &now) || (points_into_copy_locked(now) && !wrn(g_ls.header, &g_ls.orig, 8))) {
            // The header could still point at our copy. Keep the reservation until restoration succeeds or exit.
            labels_fault_locked("the labels' header could not be put back");
            return;
        }
        g_ls.redirected = false;
        g_labels_active = g_label_defs && !g_label_defs->empty();
        if (!g_labels_hooked) reset_labels_locked();
    }
};

void hk_hints(void* state) {
    LabelDraw draw;
    g_hk_hints.call<void>(state);
}

// ---- level-scaled descriptions ----

std::shared_ptr<const tooltip::Descriptions> g_descriptions;
std::atomic<bool> g_has_descriptions{false};

void on_description(DescriptionTap::ModifyEvent& ev) {
    if (!g_descriptions_state.is_on() || !g_has_descriptions.load(std::memory_order_acquire)) return;
    std::shared_ptr<const tooltip::Descriptions> descriptions;
    {
        std::lock_guard lock(g_mu);
        descriptions = g_descriptions;
    }
    if (!descriptions || descriptions->empty()) return;
    if (tooltip::select(ev, L.description, *descriptions, rdn)) return;
    disable_descriptions("the skill level could not be read");
}

// ---- node colours ----

std::shared_ptr<const std::unordered_map<uint32_t, NodeColor>> g_colors;
std::atomic<size_t> g_color_count{0};
std::shared_ptr<const LinkColors> g_links;
std::atomic<bool> g_has_links{false};

// The game has already selected both the destination and the style. This is inside the original DrawLink, so
// page_overflow has already placed the actual endpoints in its scratch entries. Nothing is written to the bundle.
void on_link(LinkTap::ModifyEvent& ev) {
    if (!g_links_state.is_on() || !g_has_links.load(std::memory_order_acquire)) return;
    const uintptr_t bundle = current_bundle();
    if (!bundle) return;
    std::shared_ptr<const LinkColors> links;
    {
        std::lock_guard lock(g_mu);
        links = g_links;
    }
    if (!links || links->empty()) return;
    thread_local LinkStyle scratch;
    if (tint_link(ev, L.link, bundle, *links, scratch, rdn)) return;
    disable_links("a link's destination or style could not be read");
}

struct Swap {
    uintptr_t at = 0;
    uint8_t old[16] = {};
    size_t n = 0;
};

// The bundle slot the game picks for `entry`'s class, and the node's colour. False: the game's colours.
bool node_slot(uintptr_t entry, const int64_t slots[4], NodeColor* out, uintptr_t* bundle_out, int64_t* slot_out) {
    if (!g_colors_on.load(std::memory_order_relaxed) || !g_color_count.load(std::memory_order_relaxed) || !entry) return false;
    uint32_t id = 0;
    uintptr_t rec = 0;
    uint8_t cls = 0;
    if (!rd(entry + static_cast<uintptr_t>(L.entry_id), &id) || !rd(entry + static_cast<uintptr_t>(L.entry_record), &rec) || !rec ||
        !rd(rec + static_cast<uintptr_t>(L.rec_class), &cls))
        return false;
    {
        std::lock_guard lock(g_mu);
        if (!g_colors) return false;
        auto it = g_colors->find(id);
        if (it == g_colors->end()) return false;
        *out = it->second;
    }
    const uintptr_t bundle = current_bundle();
    if (!bundle || !prepare(1, bundle)) return false;
    // the game's switch: class 0, 1 and 2 have their own colours, any other the neutral ones
    // kiln-game-value: sigdb @skills/TreePageDrawNodeVisual.glow (the captures' order is the switch's)
    *slot_out = slots[cls < 3 ? cls : 3];
    *bundle_out = bundle;
    return true;
}

// The game's bytes at `at` into `sw`, then `bytes` over them. A failed write keeps `sw` armed: a write that faulted part way
// (a slot across a page edge) is put back by swap_out all the same.
bool swap_in(uintptr_t at, size_t n, const uint8_t* bytes, Swap* sw) {
    if (!rdn(at, sw->old, n)) return false;
    sw->at = at, sw->n = n;
    return wrn(at, bytes, n);
}

void swap_out(const Swap& sw, const char* what) {
    if (sw.at && !wrn(sw.at, sw.old, sw.n)) turn_off(kColors, g_colors_on, KILN_CAP_REASON_FAULTED, what);
}

UiColor color_at(const uint8_t* b) {
    UiColor c;
    std::memcpy(&c.value, b, 4);
    std::memcpy(&c.intensity, b + 4, 4);
    return c;
}
void put_color(uint8_t* b, const UiColor& c) {
    std::memcpy(b, &c.value, 4);
    std::memcpy(b + 4, &c.intensity, 4);
}

void hk_visual(void* entry, void* state, uint64_t flag) {
    NodeColor c;
    uintptr_t bundle = 0;
    int64_t slot = 0;
    Swap sw;
    if (node_slot(reinterpret_cast<uintptr_t>(entry), L.glow, &c, &bundle, &slot) && (c.idle.set || c.activated.set)) {
        uint8_t now[16];
        const uintptr_t at = bundle + static_cast<uintptr_t>(slot);
        if (rdn(at, now, sizeof now)) {
            uint8_t mine[16];
            put_color(mine, paint(color_at(now), c.idle));                // {idle, activated}: two UiColors
            put_color(mine + L.color_size, paint(color_at(now + L.color_size), c.activated));
            if (!swap_in(at, sizeof mine, mine, &sw))
                turn_off(kColors, g_colors_on, KILN_CAP_REASON_FAULTED, "a node's glow colours could not be written");
        }
    }
    g_hk_visual.call<void>(entry, state, flag);
    swap_out(sw, "a node's glow colours could not be put back");
}

void hk_tooltip(void* frame, void* state, void* entry) {
    NodeColor c;
    uintptr_t bundle = 0;
    int64_t slot = 0;
    Swap sw;
    if (node_slot(reinterpret_cast<uintptr_t>(entry), L.key, &c, &bundle, &slot) && c.key.set) {
        uint8_t now[8];
        const uintptr_t at = bundle + static_cast<uintptr_t>(slot);
        if (rdn(at, now, sizeof now)) {
            uint8_t mine[8];
            put_color(mine, paint(color_at(now), c.key));
            if (!swap_in(at, sizeof mine, mine, &sw))
                turn_off(kColors, g_colors_on, KILN_CAP_REASON_FAULTED, "a node's hover-card colour could not be written");
        }
    }
    g_hk_tooltip.call<void>(frame, state, entry);
    swap_out(sw, "a node's hover-card colour could not be put back");
}

// ---- load ----

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(str(n), out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(str(n), out) == KILN_OK; }

struct Fn {
    uintptr_t hints = 0, visual = 0, tooltip = 0;
};

bool in(int64_t v, int64_t lo, int64_t hi) { return v >= lo && v <= hi; }

// Link colours need the bundle but do not depend on the page's class colours.
const char* load_common() {
    if (!cst("preview/ui.bundle", &L.bundle) || !in(L.bundle, 0, 1 << 12)) return "the UI bundle's place is missing";
    if (!sym("preview/UiContext", &g_ui_context)) return "preview/UiContext is missing";
    return nullptr;
}

const char* load_keys() {
    const char* names[4] = {"skills/ui.key_warrior", "skills/ui.key_mage", "skills/ui.key_ranger", "skills/ui.key_neutral"};
    if (!cst("skills/ui.color_size", &L.color_size)) return "a constant of the UI bundle is missing";
    for (int c = 0; c < 4; ++c)
        if (!cst(names[c], &L.key[c])) return "a key colour's place is missing";
    const int64_t kField = 1 << 20;  // kiln-game-value: not a game value: Kiln's sanity bound on an offset
    bool ok = in(L.color_size, 8, 8);  // kiln-game-value: sigdb skills/ui.color_size (a UiColor: two words)
    for (int c = 0; c < 4; ++c) ok &= in(L.key[c], 0, kField);
    if (!ok) return "the UI bundle's layout does not check out";
    return nullptr;
}

const char* load_links() {
    LinkLayout& l = L.link;
    if (!cst("skills/page.entries", &l.entries) || !cst("skills/page.entry_size", &l.stride) ||
        !cst("skills/page.entry_id", &l.id) || !cst("skills/page.node_cap", &l.capacity) ||
        !cst("skills/ui.link_configs", &l.configs) || !cst("skills/ui.link_size", &l.size) ||
        !cst("skills/ui.link_core", &l.core) || !cst("skills/ui.link_glow", &l.glow) || !l.ok())
        return "the SKILLS link layout is missing or invalid";
    return nullptr;
}

const char* load_labels(Fn* fn) {
    if (!cst("skills/ui.class_hints", &L.hints) || !cst("skills/ui.class_hints_count", &L.hints_count) ||
        !cst("skills/ui.ring_radius", &L.ring) || !cst("skills/hint.size", &L.hint.size) || !cst("skills/hint.label", &L.hint.label) ||
        !cst("skills/hint.primary", &L.hint.primary) || !cst("skills/hint.color", &L.hint.color) ||
        !cst("skills/hint.direction", &L.hint.direction) || !cst("skills/hint.distance", &L.hint.distance))
        return "a constant of skills.labels is missing";
    const int64_t kField = 1 << 20;  // kiln-game-value: not a game value: Kiln's sanity bound on an offset
    if (!L.hint.ok() || !in(L.hints, 0, kField) || L.hints_count != L.hints + 4 || !in(L.ring, 0, kField))
        return "the labels' layout does not check out";
    if (!sym("skills/ClassHints", &fn->hints) || !sym("skills/TreeCanvasW", &g_canvas_w) || !sym("skills/TreeCanvasH", &g_canvas_h) ||
        !sym("skills/TreeCanvasHalf", &g_canvas_half))
        return "a symbol of skills.labels is missing";
    return nullptr;
}

const char* load_colors(Fn* fn) {
    const char* names[4] = {"skills/ui.glow_warrior", "skills/ui.glow_mage", "skills/ui.glow_ranger", "skills/ui.glow_neutral"};
    for (int c = 0; c < 4; ++c)
        if (!cst(names[c], &L.glow[c])) return "a glow colour's place is missing";
    if (!cst("skills/ui.glow_size", &L.glow_size) || !cst("skills/page.entry_record", &L.entry_record) ||
        !cst("skills/page.entry_id", &L.entry_id) || !cst("skills/page.rec_class", &L.rec_class))
        return "a constant of skills.node_colors is missing";
    const int64_t kField = 1 << 20;  // kiln-game-value: not a game value: Kiln's sanity bound on an offset
    bool ok = L.glow_size == 2 * L.color_size && in(L.entry_record, 0, 1 << 12) && in(L.entry_id, 0, 1 << 12) && in(L.rec_class, 0, 1 << 12);
    for (int c = 0; c < 4; ++c) ok &= in(L.glow[c], 0, kField);
    if (!ok) return "the node colours' layout does not check out";
    if (!sym("skills/TreePageDrawNodeVisual", &fn->visual) || !sym("skills/TreePageDrawTooltip", &fn->tooltip))
        return "a symbol of skills.node_colors is missing";
    return nullptr;
}

// One feature's gate: resolved, qualified. False with the caps row lowered and a line logged.
bool usable(const char* feature, const char* what) {
    if (!g_api->feature(str(feature))) return false;  // the resolver lowered it
    char q[64];
    std::snprintf(q, sizeof q, "qualified/%s", feature);
    if (g_api->feature(str(q))) return true;
    char why[200];
    std::snprintf(why, sizeof why, "%s is not qualified for this game build (its layout was measured on others)", feature);
    logf(KILN_LOG_INFO, "skills: %s stay the game's: %s", what, why);
    lower(feature, KILN_CAP_REASON_SYMBOL_MISSING, why);
    return false;
}

}  // namespace

void init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!api || api->side() != KILN_SIDE_CLIENT) return;  // a dedicated server draws no SKILLS page
    const bool want_labels = usable(kLabels, "the SKILLS page's labels");
    const bool want_colors = usable(kColors, "the SKILLS page's node colours");
    const bool want_links = usable(kLinks, "the SKILLS page's link colours");
    if (usable(kDescriptions, "the SKILLS page's level-scaled descriptions")) {
        auto& d = L.description;
        if (!cst("skills/page.entry_id", &d.id) || !cst("skills/page.entry_record", &d.record) ||
            !cst("skills/page.rec_max_level", &d.max_level) || !cst("skills/ui.rec_level", &d.level) ||
            !cst("skills/ui.rec_low", &d.low) || !cst("skills/ui.rec_unlocked", &d.unlocked) || !d.ok()) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's level-scaled descriptions stay at level one: the SKILLS level layout is missing or invalid");
            lower(kDescriptions, KILN_CAP_REASON_SYMBOL_MISSING, "the SKILLS level layout is missing or invalid");
        } else {
            auto sub = DescriptionTap::modify(owner, &on_description, 0, KILN_GF_SUB_CHECKED, "skills/TreePageDescriptionTag", [](KilnHandle) {
                disable_descriptions("the checked description tap was disabled");
            });
            if (sub.ok()) {
                (void)sub.detach();
                g_descriptions_state.mark_hooked();
            } else {
                logf(KILN_LOG_WARN, "skills: the SKILLS page's level-scaled descriptions stay at level one: the checked description tap did not install");
                lower(kDescriptions, KILN_CAP_REASON_FAULTED, "the checked description tap did not install");
            }
        }
    }
    if (!want_labels && !want_colors && !want_links) return;
    Fn fn;
    if (const char* why = load_common()) {
        logf(KILN_LOG_WARN, "skills: the SKILLS page's labels and colours stay the game's: %s", why);
        if (want_labels) lower(kLabels, KILN_CAP_REASON_SYMBOL_MISSING, why);
        if (want_colors) lower(kColors, KILN_CAP_REASON_SYMBOL_MISSING, why);
        if (want_links) lower(kLinks, KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }
    if (want_links) {
        if (const char* why = load_links()) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's link colours stay the game's: %s", why);
            lower(kLinks, KILN_CAP_REASON_SYMBOL_MISSING, why);
        } else {
            auto sub = LinkTap::modify(owner, &on_link, 0, KILN_GF_SUB_CHECKED, "skills/TreePageLinkStyle", [](KilnHandle) {
                disable_links("the checked link style tap was disabled");
            });
            if (sub.ok()) {
                (void)sub.detach();
                g_links_state.mark_hooked();
            } else {
                logf(KILN_LOG_WARN, "skills: the SKILLS page's link colours stay the game's: the checked link style tap did not install");
                lower(kLinks, KILN_CAP_REASON_FAULTED, "the checked link style tap did not install");
            }
        }
    }
    if (!want_labels && !want_colors) return;
    if (const char* why = load_keys()) {
        logf(KILN_LOG_WARN, "skills: the SKILLS page's labels and node colours stay the game's: %s", why);
        if (want_labels) lower(kLabels, KILN_CAP_REASON_SYMBOL_MISSING, why);
        if (want_colors) lower(kColors, KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }
    if (want_labels) {
        if (const char* why = load_labels(&fn)) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's labels stay the game's: %s", why);
            lower(kLabels, KILN_CAP_REASON_SYMBOL_MISSING, why);
        } else if (!g_hk_hints.install(api, owner, fn.hints, reinterpret_cast<void*>(&hk_hints), "skills.labels/ClassHints")) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's labels stay the game's: its hook did not install");
            lower(kLabels, KILN_CAP_REASON_FAULTED, "the hook of the page's labels did not install");
        } else {
            boot_label_memory();
        }
    }
    if (want_colors) {
        if (const char* why = load_colors(&fn)) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's node colours stay the game's: %s", why);
            lower(kColors, KILN_CAP_REASON_SYMBOL_MISSING, why);
        } else if (!g_hk_visual.install(api, owner, fn.visual, reinterpret_cast<void*>(&hk_visual), "skills.node_colors/DrawNodeVisual") ||
                   !g_hk_tooltip.install(api, owner, fn.tooltip, reinterpret_cast<void*>(&hk_tooltip), "skills.node_colors/DrawTooltip")) {
            g_hk_tooltip.revoke();
            g_hk_visual.revoke();
            logf(KILN_LOG_WARN, "skills: the SKILLS page's node colours stay the game's: a hook did not install");
            lower(kColors, KILN_CAP_REASON_FAULTED, "a hook of the page's node colours did not install");
        } else {
            g_colors_hooked = true;
        }
    }
}

void ready(bool node_texts) {
    if (!node_texts) {
        if (g_descriptions_state.retire_hooked()) {
            logf(KILN_LOG_WARN, "skills: the SKILLS page's level-scaled descriptions stay at level one: the client cannot register skill descriptions");
            lower(kDescriptions, KILN_CAP_REASON_SERVICE_MISSING, "the client cannot register skill descriptions");
        }
    } else if (g_descriptions_state.ready()) {
        logf(KILN_LOG_INFO, "skills: node descriptions can show level-scaled values (skills.tooltip_values)");
    }
    {
        std::lock_guard lock(g_mu);
        if (g_labels_hooked && !g_labels_on.exchange(true))
            logf(KILN_LOG_INFO, "skills: mods can move, recolour, retext and hide the SKILLS page's labels and add their own (skills.labels)");
    }
    if (g_colors_hooked && !g_colors_on.exchange(true))
        logf(KILN_LOG_INFO, "skills: mods can give the SKILLS page's nodes their own colours (skills.node_colors)");
    if (g_links_state.ready())
        logf(KILN_LOG_INFO, "skills: mods can tint incoming links on the SKILLS page (skills.link_colors)");
}

void shutdown_labels() {
    std::lock_guard lock(g_mu);
    if (!g_labels_hooked.exchange(false)) return;
    g_labels_on = false;
    g_label_defs.reset();
    if (!g_ls.redirected) reset_labels_locked();
}

bool labels_on() { return g_labels_on.load(); }
bool colors_on() { return g_colors_on.load(); }

void set_descriptions(tooltip::Descriptions descriptions) {
    const bool any = !descriptions.empty();
    auto next = std::make_shared<const tooltip::Descriptions>(std::move(descriptions));
    std::lock_guard lock(g_mu);
    g_descriptions = std::move(next);
    g_has_descriptions.store(any, std::memory_order_release);
}

void set_labels(std::vector<LabelDef> defs) {
    std::lock_guard lock(g_mu);
    if (!g_labels_hooked) return;
    const bool any = !defs.empty();
    g_label_defs = std::make_shared<const std::vector<LabelDef>>(std::move(defs));
    ++g_label_gen;
    g_labels_active = any || g_ls.redirected;
}

void set_colors(std::unordered_map<uint32_t, NodeColor> colors, LinkColors links) {
    const bool any_links = !links.empty();
    auto next_colors = std::make_shared<const std::unordered_map<uint32_t, NodeColor>>(std::move(colors));
    auto next_links = std::make_shared<const LinkColors>(std::move(links));
    std::lock_guard lock(g_mu);
    g_color_count = next_colors->size();
    g_colors = std::move(next_colors);
    g_links = std::move(next_links);
    g_has_links.store(any_links, std::memory_order_release);
}

KilnResult labels(std::vector<KilnSkillsCanvasLabel>* out) {
    out->clear();
    if (!g_labels_on.load()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    if (!g_labels_on) return KILN_ERR_UNAVAILABLE;
    const uintptr_t bundle = current_bundle();
    if (!bundle) return KILN_ERR_NOT_FOUND;
    std::vector<Drawn> drawn;
    Geometry geo;
    if (g_ls.bundle == bundle && g_ls.gen == g_label_gen) {  // what the page drew last
        drawn = g_ls.drawn;
        geo = g_ls.geo;
    } else {
        // not drawn since the definitions changed: from the game's rows (the header the game had, when Kiln's is in)
        const uintptr_t header = bundle + static_cast<uintptr_t>(L.hints);
        uint64_t hv = 0;
        if (!rd(header, &hv)) return KILN_ERR_NOT_FOUND;
        if (g_ls.bundle == bundle && g_ls.redirected && points_into_copy_locked(hv)) hv = g_ls.orig;
        std::vector<uint8_t> rows;
        std::vector<Hint> game;
        UiColor keys[4];
        if (!read_game(bundle, header, hv, &rows, &game, &geo, keys)) return KILN_ERR_NOT_FOUND;
        // the key colours of the page's last build: on the UI thread a hover card may hold a node's colour in its class's slot
        if (g_ls.bundle == bundle && g_ls.gen) std::copy(g_ls.keys, g_ls.keys + 4, keys);
        drawn = build_labels(game, defs_of(g_label_defs), geo, keys).drawn;
    }
    for (const Drawn& d : drawn) {
        KilnSkillsCanvasLabel l{};
        l.tag = d.hint.tag();
        l.game_tag = d.game ? d.game_tag : 0;
        std::memcpy(l.guid, d.hint.label, 16);
        point_of(geo, d.hint.direction, d.hint.distance, &l.x, &l.y);
        l.direction = d.hint.direction;
        l.distance = d.hint.distance;
        l.color = d.hint.color.value;
        l.intensity = d.hint.color.intensity;
        l.primary = d.hint.primary ? 1 : 0;
        l.source = static_cast<uint8_t>(!d.game ? KILN_SKILLS_LABEL_MOD : d.changed ? KILN_SKILLS_LABEL_CHANGED : KILN_SKILLS_LABEL_GAME);
        std::snprintf(l.mod, sizeof l.mod, "%s", d.game && !d.changed ? "" : d.owner_id.c_str());
        out->push_back(l);
    }
    return KILN_OK;
}

}  // namespace kiln::skills::look
