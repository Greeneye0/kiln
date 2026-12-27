// SPDX-License-Identifier: MIT
// gate: binder definitions (the layer store's back-end for field edits of a resource: compare-before-write in place through write_batch after the store's flushes, or a new put through kiln.assets)
// kiln.content: field edits of a resource composed with the data rules (kiln.internal.resource_rules, include/kiln_resource_rules.h).
//
// A data rule (a data file's change, a clone's own field, a list a rule made longer) is a layer in the store, written where the
// game was served the resource when the world's registries were listed: its home. A field edit (Kiln.Api's Overrides,
// ReflectedResource.Set) lies there too, under the rules when it was made before the world, over them when it was made while the
// world runs ("edits in place" below): the game's registries keep the pointer they got at the world's start, so only what stands in
// that block reaches a creature, an item or a buff.
//
// Served copies, the exception: over an override another mod put while this world runs, a field edit is served at another address.
// Without this file the edit's copy kept the rules' values of the moment it was made, lost them when it was made before the world
// and again during it, and carried them into the next world, where the rules went on once more. Here one record per edited resource
// keeps the bytes without rules and the edits, and composes, in the same order (docs/kiln/services/gamedata.md):
//   1. the bytes without rules (read: store_pristine over the served block, lists outside it brought in);
//   2. the edits made before the world started;
//   3. the current value of every slot with a layer on the home block, and each list a rule moved: read where it lies and put
//      behind the copy, its offset corrected (the walk below, ResourceCopy.cs's in C++);
//   4. the edits made while the world runs.
// It composes again after a store batch that changed an address the composition read (store_follow_flushes: no follower, so one
// relaxed atomic read per flush, while no edited resource has a home), in place when the size and every list header are the same
// (write_batch, as rules write), else as a new put: kiln.assets never frees what it served, so a reader that holds the old block
// keeps valid bytes, and the game takes the new block at its next lookup. Users that keep a pointer (arsenals, Kiln's own perk and
// sequence registrations) see an in-place change at once and a new block with the next world, as before. At the world's end every
// record is put without rules and with all its edits, or goes in place, and every edit counts as made before the next world.
#include "resource_rules.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <utility>

#include "../assets/kiln_assets_internal.h"
#include "code_frontend.h"
#include "gamedata.h"
#if KC_GAMEDATA
#include "template_flags.h"
#endif

namespace kc::rr {

namespace {

using gd::TType;

// ============================================================================================= the walk ============
// Every reference inside a value of a type: through its structs and fixed arrays, not through the references themselves
// (ResourceCopy.LinksOf). Types are never freed, so a list of them is kept per type.
struct Link {
    std::string name;
    uint32_t offset = 0;
    uint32_t kind = 0;
    const TType* inner = nullptr;
};

std::mutex g_links_mu;  // under it only the type graph's own lock (gamedata_types.cpp) is taken
std::map<const TType*, std::vector<Link>> g_links;

void collect(const TType* type, uint32_t offset, const std::string& name, std::vector<Link>* links, int depth) {
    const TType* t = type ? type->resolved() : nullptr;
    if (!t || depth > 32) return;
    switch (t->kind) {
        case gd::K_STRUCT:
            for (const gd::TField& f : t->fields) collect(f.type(), offset + f.offset, name.empty() ? f.name : name + "." + f.name, links, depth + 1);
            break;
        case gd::K_ARRAY: {
            const TType* e = t->inner() ? t->inner()->resolved() : nullptr;
            const uint32_t es = e && e->size ? e->size : (t->count ? t->size / t->count : 0);
            if (!e || !es) break;
            const size_t before = links->size();
            for (uint32_t i = 0; i < t->count; ++i) {
                collect(e, offset + i * es, name + "[" + std::to_string(i) + "]", links, depth + 1);
                if (links->size() == before) break;  // plain elements
            }
            break;
        }
        case gd::K_BLOBARRAY:
        case gd::K_BLOBOPT:
        case gd::K_BLOBSTRING:
        case gd::K_BLOBVAR:
            links->push_back(Link{name, offset, t->kind, t->inner() ? t->inner()->resolved() : nullptr});
            break;
        default:
            break;
    }
}

const std::vector<Link>& links_of(const TType* t) {
    std::lock_guard lock(g_links_mu);
    auto it = g_links.find(t);
    if (it == g_links.end()) {
        std::vector<Link> l;
        collect(t, 0, "", &l, 0);
        it = g_links.emplace(t, std::move(l)).first;
    }
    return it->second;  // a map's element stays where it is, and none is ever erased
}

size_t align16(size_t n) { return (n + 15) & ~size_t(15); }

// A list of the resource's own bytes that a rule moved out (its header now points elsewhere): an edit inside it changes
// nothing the game reads (condition 5 of PART-B-DESIGN.md).
struct Replaced {
    std::string name;
    size_t begin = 0, end = 0;
};

// A list read() brought in behind a block (it lay outside it): where it lies in memory and in the bytes. A rule may write there.
struct Source {
    uintptr_t addr = 0;
    size_t size = 0, place = 0;
};

// A list of the resource's own bytes: its header, and what it refers to.
struct List {
    std::string name;
    size_t head = 0, need = 0, begin = 0, end = 0;
};

// The bytes `out`: [0, own) the resource's own, whose offsets are relative to the bytes; [0, mapped) of them lie at `home` in
// memory, and each of `sources` at its address (home 0: the bytes are nowhere, so nothing outside them may be followed).
// Each list that lies outside the own bytes, and with `before`, each list whose header a rule changed (the rule wrote it in
// memory, so its offset is relative to that), is read where it lies and put behind them, its offset corrected; a list brought
// in that points back into the bytes is pointed there again.
struct Walk {
    std::vector<uint8_t>* out = nullptr;
    size_t own = 0, mapped = 0;
    uintptr_t home = 0;
    const std::vector<Source>* sources = nullptr;
    bool pristine = false;                                      // what is brought in goes without the rules' values (read())
    const std::vector<uint8_t>* before = nullptr;              // the own bytes before the rules' values
    std::vector<std::pair<uintptr_t, size_t>>* ranges = nullptr;  // memory that was read (a rule's lists)
    std::vector<Replaced>* replaced = nullptr;
    std::vector<std::pair<size_t, size_t>>* heads = nullptr;    // where the headers are (the in-place test)
    std::vector<List>* lists = nullptr;                         // every list that lies in the own bytes
    std::string why;
    std::vector<std::string> path;
    std::set<std::pair<size_t, const TType*>> seen;
    std::map<std::pair<uintptr_t, size_t>, size_t> copied;

    static constexpr int kMaxDepth = 32;
    static constexpr size_t kMaxBytes = size_t{64} << 20;

    std::string where() const {
        std::string w;
        for (const std::string& p : path) w += (w.empty() ? "" : ".") + p;
        return w;
    }
    bool fail(const std::string& what) {
        why = "the list '" + where() + "' " + what;
        return false;
    }
    int32_t i32(const std::vector<uint8_t>& b, size_t at) const {
        int32_t v = 0;
        std::memcpy(&v, b.data() + at, 4);
        return v;
    }
    uint32_t u32(const std::vector<uint8_t>& b, size_t at) const {
        uint32_t v = 0;
        std::memcpy(&v, b.data() + at, 4);
        return v;
    }
    void put32(size_t at, int64_t v) {
        const int32_t x = static_cast<int32_t>(v);
        std::memcpy(out->data() + at, &x, 4);
    }
    // where a place of the own bytes lies in memory (0: not known)
    uintptr_t mem_of(size_t place) const {
        if (home && place < mapped) return home + place;
        if (sources)
            for (const Source& s : *sources)
                if (place >= s.place && place - s.place < s.size) return s.addr + (place - s.place);
        return 0;
    }
    // the place in the own bytes of memory [a, a + n) (-1: not in them)
    int64_t place_of(uintptr_t a, uint64_t n) const {
        if (home && a >= home && a - home <= mapped && n <= mapped - (a - home)) return static_cast<int64_t>(a - home);
        if (sources)
            for (const Source& s : *sources)
                if (a >= s.addr && a - s.addr <= s.size && n <= s.size - (a - s.addr)) return static_cast<int64_t>(s.place + (a - s.addr));
        return -1;
    }

    // How many bytes the link's header at `head` of `b` refers to, and its element type (0: none).
    uint64_t extent(const Link& link, const std::vector<uint8_t>& b, size_t head, const TType** inner, uint64_t* count) const {
        *inner = link.inner;
        *count = 1;
        switch (link.kind) {
            case gd::K_BLOBARRAY:
                if (!link.inner || !link.inner->size) return 0;
                *count = u32(b, head + 4);
                return *count * link.inner->size;
            case gd::K_BLOBOPT:
                return link.inner && link.inner->size ? link.inner->size : 0;
            case gd::K_BLOBSTRING:
                *inner = nullptr;
                return u32(b, head + 4);
            case gd::K_BLOBVAR: {
                const uint32_t hash = u32(b, head);
                if (!hash) return 0;
                const TType* vt = gd::type_hash(hash);
                *inner = vt ? vt->resolved() : nullptr;
                return u32(b, head + 8);
            }
            default:
                return 0;
        }
    }

    bool bring(uintptr_t target, uint64_t size, size_t* place) {
        if (const auto it = copied.find({target, static_cast<size_t>(size)}); it != copied.end()) return *place = it->second, true;
        const size_t at = align16(out->size());
        if (size > kMaxBytes || at > kMaxBytes - size) return fail("is too large to copy");
        out->resize(align16(at + size + 1), 0);  // a zero byte behind it at least: a text's end
        if (!rd(target, out->data() + at, static_cast<size_t>(size))) return fail("could not be read there");
        if (pristine) store_pristine(target, static_cast<size_t>(size), out->data() + at);  // a leaf lock
        copied[{target, static_cast<size_t>(size)}] = at;
        if (ranges) ranges->emplace_back(target, static_cast<size_t>(size));
        *place = at;
        return true;
    }

    // The value of `type` at `at` in the bytes; at >= own (a list brought in): `from` is where it lies in memory.
    bool visit(const TType* type, size_t at, uintptr_t from, int depth) {
        for (const Link& link : links_of(type)) {
            const size_t head = at + link.offset;
            const size_t field = link.kind == gd::K_BLOBVAR ? head + 4 : head;  // the offset itself
            const size_t need = link.kind == gd::K_BLOBVAR ? 12 : link.kind == gd::K_BLOBOPT ? 4 : 8;
            if (head + need > out->size()) continue;
            const int32_t rel = i32(*out, field);
            if (rel == 0) continue;
            const TType* inner = nullptr;
            uint64_t count = 1;
            const uint64_t size = extent(link, *out, head, &inner, &count);
            if (size == 0) continue;
            path.push_back(link.name);
            const uintptr_t fmem = at < own ? mem_of(field) : from + (field - at);  // where the offset lies in memory (0: unknown)
            const uintptr_t target = fmem ? fmem + static_cast<intptr_t>(rel) : 0;
            // a header of the own bytes a rule changed: its list is the rule's, read where it lies; the one it replaced is dead
            const bool rule =
                before && fmem && head + need <= own && std::memcmp(out->data() + head, before->data() + head, need) != 0;
            if (rule && replaced) {
                const int32_t was = i32(*before, field);
                const TType* bi = nullptr;
                uint64_t bc = 0;
                const uint64_t bsize = was ? extent(link, *before, head, &bi, &bc) : 0;
                const int64_t bplace = static_cast<int64_t>(field) + was;
                if (bsize && bplace >= 0 && static_cast<uint64_t>(bplace) + bsize <= own)
                    replaced->push_back(Replaced{where(), static_cast<size_t>(bplace), static_cast<size_t>(bplace + bsize)});
            }
            // the own bytes' offsets are relative to the bytes; a rule's header and a list brought in are relative to memory
            const bool bytes_relative = at < own && !rule;
            int64_t place0 = -1;
            if (bytes_relative) {
                const int64_t p = static_cast<int64_t>(field) + rel;
                if (p >= 0 && static_cast<uint64_t>(p) + size <= own) place0 = p;
            } else if (!rule && target) {
                place0 = place_of(target, size);
            }
            size_t place = place0 >= 0 ? static_cast<size_t>(place0) : 0;
            if (place0 < 0) {
                if (!target) return fail("lies outside the resource's own bytes, and where they are served is not known");
                if (link.kind == gd::K_BLOBVAR && !inner) return fail("holds a type this game build does not know");
                if (depth >= kMaxDepth) return fail("is nested too deep to copy");
                if (!bring(target, size, &place)) return false;
                put32(field, static_cast<int64_t>(place) - static_cast<int64_t>(field));
            } else if (!bytes_relative) {  // brought in, it refers back to the resource's own bytes
                put32(field, static_cast<int64_t>(place) - static_cast<int64_t>(field));
            }
            if (heads) heads->emplace_back(head, need);
            if (lists && place + size <= own) lists->push_back(List{where(), head, need, place, place + static_cast<size_t>(size)});
            if (inner && inner->size && depth < kMaxDepth && !links_of(inner).empty() && seen.insert({place, inner}).second)
                for (uint64_t i = 0; i < count; ++i)
                    if (!visit(inner, place + i * inner->size, place >= own ? target + i * inner->size : 0, depth + 1)) return false;
            path.pop_back();
        }
        return true;
    }
};

const TType* resource_type(uint32_t hash) {
    const TType* t = gd::type_hash(hash);
    return t ? t->resolved() : nullptr;
}

// ============================================================================================= records ===========
using KeyBytes = std::array<uint8_t, sizeof(KilnAssetKey)>;
KeyBytes key_bytes(const KilnAssetKey& k) {
    KeyBytes b{};
    std::memcpy(b.data(), &k, sizeof k);
    return b;
}

struct Edit {
    uint64_t id = 0;
    uint32_t offset = 0, size = 0;
    std::vector<uint8_t> bytes;
    bool during = false;  // made while this world runs: over the rules
};

struct Record {
    KilnAssetKey key{};
    KilnOwner owner = 0;
    std::vector<uint8_t> base;  // without rules (read)
    std::vector<Edit> edits;
    uintptr_t home = 0;         // where the rules are in this world (0: no world, or not found)
    size_t home_size = 0;
    std::vector<Source> sources;  // lists the bytes without rules brought in from outside the home block
    std::set<uintptr_t> ours;   // every block put for it (never freed)
    uintptr_t served = 0;       // the last one
    std::vector<uint8_t> composed;  // its bytes
    std::vector<std::pair<size_t, size_t>> heads;
    std::vector<std::pair<uintptr_t, size_t>> watch;  // what the composition read: a change there composes again
    bool keep = false;          // no edits: served with the rules until the world ends (they lie on a block of ours)
    std::set<std::string> warned;
    // The usual case: the edits lie in the block the game reads (home, its size, the lists outside it), as store_edit writes them, and
    // nothing of ours is served. The members above that name a served copy are empty then.
    bool in_place = false;
    bool kept = false;              // home is a block kiln.assets made: never freed, so it can be written after another one is served
    std::map<uint32_t, Edit> laid;  // what lies in the block now, by offset: the edits, unless it was not the resource's when they changed
    std::vector<List> lists;        // the bytes' lists (list_pins: some edit over the rules lies in one), once asked for
    bool lists_known = false;
    size_t list_pins = 0;
};

std::map<KeyBytes, Record> g_records;  // under store_mutex()
std::set<Record*> g_followed;          // the records a store batch may concern (follow); a map's elements stay where they are
bool g_running = false;                // a world's registries are listed and the rules go on (world_begin .. world_end)
// No edit is written into the game's blocks: a dedicated server's world is over (world_over), or the process exits (exit_begins).
bool g_closed = false;
std::atomic<bool> g_exit{false};
// The numbers of edits made before the world that runs, whose record was dropped to be put again (KILN_RESOURCE_RULES_FORGET, and an
// edit put on other bytes): they still lie under the rules then. Empty while no world runs.
std::set<uint64_t> g_under;

// What read gives for a record (its bytes without rules, with every edit in), for a reader that may not take the store's lock.
std::mutex g_clean_mu;  // leaf
std::map<KeyBytes, std::vector<uint8_t>> g_clean;

std::atomic<uint64_t> g_follows{0}, g_composed{0}, g_in_place{0}, g_puts{0}, g_walks{0};

std::string key_text(const KilnAssetKey& k) {
    char b[80];
    const uint8_t* g = k.guid;
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x type 0x%08x", g[3], g[2], g[1], g[0],
                  g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15], k.type);
    return b;
}

void say(char* why, size_t cap, const std::string& text) {
    if (!why || !cap) return;
    const size_t n = std::min(cap - 1, text.size());
    std::memcpy(why, text.data(), n);
    why[n] = 0;
}

std::vector<uint8_t> clean_of(const Record& r) {
    std::vector<uint8_t> b = r.base;
    for (const Edit& e : r.edits) std::memcpy(b.data() + e.offset, e.bytes.data(), e.size);
    return b;
}

void publish_clean(const KeyBytes& k, const Record* r) {
    std::lock_guard lock(g_clean_mu);
    if (r) g_clean[k] = clean_of(*r);
    else g_clean.erase(k);
}

void on_flush(const uintptr_t* moved, size_t count);
void warn_list_replaced(Record& r);

// The store calls on_flush while some record has to know what its batches changed: a served copy with a home (the rules may change
// under it), or an edit over the rules in a list, which a rule may replace. An edit in a field of the resource itself needs nothing.
void follow(Record& r) {
    if (r.in_place ? r.home && r.list_pins : r.home != 0) g_followed.insert(&r);
    else g_followed.erase(&r);
    store_follow_flushes(g_followed.empty() ? nullptr : &on_flush);
}
void drop_record(std::map<KeyBytes, Record>::iterator it) {
    g_followed.erase(&it->second);
    store_follow_flushes(g_followed.empty() ? nullptr : &on_flush);
    g_records.erase(it);
}

struct Composition {
    std::vector<uint8_t> bytes;
    std::vector<std::pair<size_t, size_t>> heads;
    std::vector<std::pair<uintptr_t, size_t>> watch;
    std::vector<Replaced> replaced;
};

// The four layers. false + *why: a list could not be followed.
bool compose(const Record& r, const TType* type, Composition* c, std::string* why) {
    const size_t own = r.base.size();
    c->bytes = r.base;
    for (const Edit& e : r.edits)
        if (!e.during) std::memcpy(c->bytes.data() + e.offset, e.bytes.data(), e.size);
    // the block the rules write: what read() gave for it, and lists it brought in behind it (when the game's or another put's
    // lists lay outside) or the next world's block of ours, which holds those too
    const bool home = r.home && r.home_size && r.home_size <= own;
    const std::vector<uint8_t> before = c->bytes;
    if (home) {
        store_layered(r.home, r.home_size, [&](uintptr_t a, uint8_t n, const uint8_t* now) { std::memcpy(c->bytes.data() + (a - r.home), now, n); });
        c->watch.emplace_back(r.home, r.home_size);
        for (const Source& src : r.sources) {
            store_layered(src.addr, src.size, [&](uintptr_t a, uint8_t n, const uint8_t* now) {
                std::memcpy(c->bytes.data() + src.place + (a - src.addr), now, n);
            });
            c->watch.emplace_back(src.addr, src.size);
        }
    }
    Walk w;
    w.out = &c->bytes, w.own = own, w.mapped = home ? r.home_size : 0, w.home = home ? r.home : 0, w.before = home ? &before : nullptr;
    w.sources = home ? &r.sources : nullptr;
    w.ranges = &c->watch, w.replaced = &c->replaced, w.heads = &c->heads;
    if (!w.visit(type, 0, w.home, 0)) return *why = w.why, false;
    for (const Edit& e : r.edits)
        if (e.during) std::memcpy(c->bytes.data() + e.offset, e.bytes.data(), e.size);
    return true;
}

// Whether the block gives `base` without rules and edits (as read() does), and the lists read() brought in behind it (they lay outside
// it): where each lies in memory.
bool gives(uintptr_t home, size_t n, const TType* type, const std::vector<uint8_t>& base, std::vector<Source>* lists) {
    lists->clear();
    if (!home || !n || n > base.size()) return false;
    std::vector<uint8_t> b(n);
    if (!rd(home, b.data(), n)) return false;
    store_pristine(home, n, b.data());
    if (n == base.size()) return b == base;
    Walk w;
    w.out = &b, w.own = n, w.mapped = n, w.home = home, w.pristine = true;
    if (!w.visit(type, 0, home, 0) || b != base) return false;
    for (const auto& [mem, place] : w.copied) lists->push_back(Source{mem.first, mem.second, place});
    return true;
}
// Those lists, so that the rules' values there are composed too. Empty when the bytes without rules are the block's own, or are not
// what the block gives now.
std::vector<Source> sources_of(uintptr_t home, size_t n, const TType* type, const std::vector<uint8_t>& base) {
    std::vector<Source> out;
    if (n >= base.size()) return out;
    gives(home, n, type, base, &out);
    return out;
}

const Replaced* lies_in(const Composition& c, const Edit& e) {
    for (const Replaced& x : c.replaced)
        if (e.offset < x.end && x.begin < e.offset + e.size) return &x;
    return nullptr;
}

// An accepted edit made while the world runs that a rule's list replaced: it changes nothing the game reads. Said once per list
// and resource. An edit made before the world lies under the rules (condition 3): the rule's list was made over the copy that
// holds it, so the rule decided what became of it, and nothing is said.
void warn_replaced(Record& r, const Composition& c) {
    for (const Edit& e : r.edits)
        if (const Replaced* x = e.during ? lies_in(c, e) : nullptr; x && r.warned.insert(x->name).second)
            LOGW("resource rules: %s: a field edit lies in the list '%s', which a data rule replaced: the game reads the rule's list, "
                 "so the edit has no effect there until the rule goes or the world ends",
                 key_text(r.key).c_str(), x->name.c_str());
}

const char* const kNotServed = "the game does not have it, and no loaded mod registers it now";

// Serves c for the record: a new block. false + *why. *under (optional): kiln.assets took it, but another owner's override, served
// before the put, stays over it (a re-put keeps its place under a newer override).
KilnResult put_block(Record& r, const KilnAssetsApi* A, Composition&& c, std::string* why, bool* under = nullptr) {
    const void* p = nullptr;
    size_t n = 0;
    const bool theirs = A->resource_data(&r.key, &p, &n) == KILN_OK && p && !r.ours.count(reinterpret_cast<uintptr_t>(p));
    KilnResult rc = A->resource_put(r.owner, &r.key, c.bytes.data(), c.bytes.size(), KILN_ASSET_PUT_OVERRIDE);
    ++g_puts;
    if (rc != KILN_OK) return *why = "kiln.assets did not take the resource (error " + std::to_string(rc) + ")", KILN_ERR_INTERNAL;
    rc = A->resource_data(&r.key, &p, &n);
    if (rc != KILN_OK || !p) return *why = kNotServed, KILN_ERR_NOT_FOUND;
    if (n != c.bytes.size() || std::memcmp(p, c.bytes.data(), n) != 0) {
        if (under) *under = theirs;
        return *why = "the game does not get the changed bytes: the resource is not one of the game's own, or another override of it "
                      "takes precedence",
               KILN_ERR_INTERNAL;
    }
    r.served = reinterpret_cast<uintptr_t>(p);
    r.ours.insert(r.served);
    r.composed = std::move(c.bytes);
    r.heads = std::move(c.heads);
    r.watch = std::move(c.watch);
    return KILN_OK;
}

// The same layout as what is served (size and every list header): written there, 8 bytes at a time, as rules write.
bool write_in_place(Record& r, const Composition& c) {
    if (!r.served || !r.ours.count(r.served) || c.bytes.size() != r.composed.size() || c.heads != r.heads) return false;
    for (const auto& [at, n] : c.heads)
        if (std::memcmp(c.bytes.data() + at, r.composed.data() + at, n) != 0) return false;
    std::vector<Write> writes;
    for (size_t at = 0; at < c.bytes.size(); at += 8) {
        const size_t n = std::min<size_t>(8, c.bytes.size() - at);
        if (std::memcmp(c.bytes.data() + at, r.composed.data() + at, n) == 0) continue;
        Write w{r.served + at, static_cast<uint8_t>(n), {}};
        std::memcpy(w.bytes, c.bytes.data() + at, n);
        writes.push_back(w);
    }
    if (writes.empty()) return true;
    uintptr_t failed = 0;
    if (write_batch(writes, &failed) != writes.size() || failed) return false;
    r.composed = c.bytes;
    return true;
}

// A rule changed something the record's composition read.
void recompose(Record& r) {
    const TType* type = resource_type(r.key.type);
    const KilnAssetsApi* A = assets_api();
    if (!type || !A) return;
    Composition c;
    std::string why;
    if (!compose(r, type, &c, &why)) {
        if (r.warned.insert("compose: " + why).second)
            LOGW("resource rules: %s: the field edits keep the rules' earlier values: %s", key_text(r.key).c_str(), why.c_str());
        return;
    }
    ++g_composed;
    warn_replaced(r, c);
    if (r.served == r.home) {  // the edits lie under the rules, on the block they write: the game reads them there
        r.watch = std::move(c.watch);
        return;
    }
    const void* p = nullptr;
    size_t n = 0;
    if (A->resource_data(&r.key, &p, &n) != KILN_OK || reinterpret_cast<uintptr_t>(p) != r.served) {
        r.watch = std::move(c.watch);  // another owner's override is served: it keeps precedence
        return;
    }
    std::vector<std::pair<uintptr_t, size_t>> watch = c.watch;
    if (write_in_place(r, c)) {
        ++g_in_place;
        r.watch = std::move(watch);
        return;
    }
    if (put_block(r, A, std::move(c), &why) != KILN_OK)
        LOGW("resource rules: %s: the field edits keep the rules' earlier values: %s", key_text(r.key).c_str(), why.c_str());
}

void on_flush(const uintptr_t* moved, size_t count) {
    std::lock_guard lock(store_mutex());
    ++g_follows;
    for (Record* p : std::vector<Record*>(g_followed.begin(), g_followed.end())) {
        Record& r = *p;
        bool hit = false;
        for (size_t i = 0; i < count && !hit; ++i)
            for (const auto& [a, n] : r.watch)
                if (moved[i] >= a && moved[i] < a + n) {
                    hit = true;
                    break;
                }
        if (hit) r.in_place ? warn_list_replaced(r) : recompose(r);
    }
}

// ============================================================================================= edits in place ===
// The game asks for a resource once per world and keeps the pointer (docs/re/content.md), so a copy served later reaches no creature,
// item or buff of that world. A field edit is at most 16 bytes, so it fits where it is: it is written into the block the game reads,
// under the rules or over them (store_edit), and nothing is served in the block's place. The copy above stays for two cases: an override
// put while this world runs (the game holds what was served before it, and it may be taken away under the edit), and a block that does
// not give the bytes the edits were made on or does not take a write.

// kiln.assets' internal table (kiln_assets_internal.h), as far as this file asks it; nullptr: not here.
const KilnAssetsInternalApi* assets_internal() {
    if (!g_api || !g_api->service) return nullptr;
    const auto* t = static_cast<const KilnAssetsInternalApi*>(
        g_api->service(KilnStr{KILN_ASSETS_INTERNAL_SERVICE, sizeof(KILN_ASSETS_INTERNAL_SERVICE) - 1}, KILN_ASSETS_INTERNAL_VERSION));
    if (!t || t->header.version != KILN_ASSETS_INTERNAL_VERSION ||
        t->header.size < offsetof(KilnAssetsInternalApi, resource_block) + sizeof(void*))
        return nullptr;
    return t->resource_late && t->resource_block ? t : nullptr;
}
// Is what `key` serves an override put while the world that runs now ran? next: asked for the world after this one, which reads
// whatever is served when it starts.
bool late_by_assets(const KilnAssetKey& key, bool next) {
    const KilnAssetsInternalApi* t = assets_internal();
    if (!t) return true;  // not known: a served copy
    return !next && t->resource_late(&key) != 0;
}
// Whose the block is: KILN_ASSETS_BLOCK_*.
uint32_t block_by_assets(const KilnAssetKey& key, uintptr_t at, size_t n) {
    const KilnAssetsInternalApi* t = assets_internal();
    return t ? t->resource_block(&key, reinterpret_cast<const void*>(at), n) : KILN_ASSETS_BLOCK_NONE;
}
bool (*g_late)(const KilnAssetKey&, bool) = &late_by_assets;  // the host test's own answers
uint32_t (*g_block)(const KilnAssetKey&, uintptr_t, size_t) = &block_by_assets;

bool served_now(const KilnAssetKey& key, uintptr_t* at, size_t* n) {
    const KilnAssetsApi* A = assets_api();
    const void* p = nullptr;
    *at = 0, *n = 0;
    if (!A || !A->resource_data || A->resource_data(&key, &p, n) != KILN_OK || !p) return false;
    *at = reinterpret_cast<uintptr_t>(p);
    return true;
}
// The block the edits lie in is the one served at this moment: only then is an edit put into it.
bool home_served(const Record& r) {
    uintptr_t at = 0;
    size_t n = 0;
    return r.home && served_now(r.key, &at, &n) && at == r.home && n == r.home_size;
}
// The block the edits lie in is still the resource's, served or not. Under an override that came while the world runs the game's
// registries hold it on, so an edit given back goes out of it all the same. A block the game does not have any more is never written:
// that memory may be anything by now.
bool home_lives(const Record& r) { return r.home && (r.kept || g_block(r.key, r.home, r.home_size) != KILN_ASSETS_BLOCK_NONE); }

// Where [place, place + n) of the bytes without rules lies in memory (0: in no part the game reads).
uintptr_t address_of(const Record& r, size_t place, size_t n) {
    if (place < r.home_size) return place + n <= r.home_size ? r.home + place : 0;
    for (const Source& s : r.sources)
        if (place >= s.place && place + n <= s.place + s.size) return s.addr + (place - s.place);
    return 0;
}

bool same(const Edit& a, const Edit& b) { return a.size == b.size && a.during == b.during && a.bytes == b.bytes; }

// How [place, place + size) stands with these edits, cut into ranges of at most kSlotBytes. false: it lies nowhere.
template <class Edits>
bool ranges_of(const Record& r, const Edits& edits, uint32_t place, uint32_t size, std::vector<EditRange>* out) {
    for (uint32_t from = place; from < place + size; from += kSlotBytes) {
        EditRange x;
        x.n = static_cast<uint8_t>(std::min<uint32_t>(kSlotBytes, place + size - from));
        x.addr = address_of(r, from, x.n);
        if (!x.addr) return false;
        std::memcpy(x.game, r.base.data() + from, x.n);
        std::memcpy(x.under, x.game, x.n);
        for (const Edit* e : edits)
            for (uint32_t i = 0; i < x.n; ++i) {
                const uint32_t at = from + i;
                if (at < e->offset || at >= e->offset + e->size) continue;
                x.edited |= static_cast<uint16_t>(1u << i);
                if (e->during) x.pinned |= static_cast<uint16_t>(1u << i), x.pin[i] = e->bytes[at - e->offset];
                else x.under[i] = e->bytes[at - e->offset];
            }
        out->push_back(x);
    }
    return true;
}
std::vector<const Edit*> laid_of(const Record& r) {
    std::vector<const Edit*> v;
    for (const auto& [at, e] : r.laid) v.push_back(&e);
    return v;
}
// The edits of `all` that reach into one of `spans` (both by offset): what decides how the spans stand.
std::vector<const Edit*> reaching(const std::vector<const Edit*>& all, const std::map<uint32_t, uint32_t>& spans) {
    std::vector<const Edit*> v;
    for (const Edit* e : all) {
        auto s = spans.lower_bound(e->offset + e->size);  // the last span that starts before the edit's end
        if (s != spans.begin() && (--s, s->first + s->second > e->offset)) v.push_back(e);
    }
    return v;
}

// What else has to know that a field of the game's data changed, as after a rule's write.
void tell(const Record& r, const std::map<uint32_t, uint32_t>& spans) {
    const TType* type = resource_type(r.key.type);
    if (!type) return;
    if (g_running)  // the player Buff room (a world's start reads everything anyway)
        store_buff_edited(type->name == "keen::BuffType", type->name == "keen::ItemInfo" || type->name == "keen::ecs::TemplateResource");
#if KC_GAMEDATA
    if (type->name == "keen::ItemInfo") {
        for (const Edit& e : r.edits)
            if (spans.count(e.offset) && e.size <= kSlotBytes)
                store_guard_item_edit(e.offset, static_cast<uint8_t>(e.size), e.bytes.data(), r.base.data() + e.offset);
    } else if (type->name == "keen::BalancingTable" && g_running) {
        gd_section_written(KILN_GD_BALANCE);  // kiln.progression's and kiln.items' values read from the table
        gd_balance_items_written();
    } else if (type->name == "keen::ecs::TemplateResource" && g_running && r.home) {
        if (const uintptr_t w = active_world())
            gd::template_flags::sync_resource_spans(r.key.guid, r.home, r.home_size, spans, w,
                                                    active_kind() == KILN_WORLD_SERVER, &rd);
    }
#else
    (void)spans;
#endif
}

// Makes the block hold the record's edits (all: written out whatever lay there before, for a world that begins). Only what differs
// from what lies there costs work. false + *why: a write did not land, and the block is as it was before the call.
bool lay(Record& r, bool all, std::string* why) {
    std::map<uint32_t, uint32_t> spans;  // offset -> size, of what changes
    auto change = [&](uint32_t at, uint32_t size) {
        uint32_t& s = spans[at];
        s = std::max(s, size);
    };
    std::map<uint32_t, const Edit*> next;
    for (const Edit& e : r.edits) {
        next[e.offset] = &e;
        const auto was = r.laid.find(e.offset);
        if (all || was == r.laid.end() || !same(was->second, e)) change(e.offset, e.size);
    }
    for (const auto& [at, e] : r.laid)
        if (!next.count(at) || next[at]->size != e.size) change(at, e.size);
    if (spans.empty()) return true;
    std::vector<const Edit*> now;
    for (const Edit& e : r.edits) now.push_back(&e);
    std::vector<EditRange> to;
    const std::vector<const Edit*> after = reaching(now, spans);
    for (const auto& [at, size] : spans)
        if (!ranges_of(r, after, at, size, &to)) return *why = "the field lies in no memory the game reads", false;
    uintptr_t failed = 0;
    bool dependent = false;
    if (!store_edit(to, &failed, &dependent)) {
        std::vector<EditRange> back;
        const std::vector<const Edit*> before = reaching(laid_of(r), spans);
        for (const auto& [at, size] : spans) ranges_of(r, before, at, size, &back);
        uintptr_t again = 0;
        store_edit(back, &again);
        return *why = "the game's memory did not take the write", false;
    }
    for (const auto& [at, size] : spans) r.laid.erase(at);
    for (const Edit& e : r.edits)
        if (spans.count(e.offset)) r.laid[e.offset] = e;
    if (dependent) {  // a formula of a rule reads this field: computed again now (only for an edit under the rules that changes while a world runs)
        std::string err;
        store_flush(&err);
    }
    tell(r, spans);
    return true;
}

// The bytes' lists, found once per record: an edit in a list has to know whether a rule replaced it.
const std::vector<List>& lists_of(Record& r) {
    if (!r.lists_known) {
        r.lists_known = true;
        ++g_walks;
        std::vector<uint8_t> b = r.base;
        Walk w;
        w.out = &b, w.own = b.size(), w.lists = &r.lists;
        if (const TType* type = resource_type(r.key.type)) w.visit(type, 0, 0, 0);
    }
    return r.lists;
}
bool in_a_list(const Record& r, const Edit& e) {
    const TType* type = resource_type(r.key.type);
    return type && e.offset >= type->size;  // the resource's own struct comes first, its lists after it
}
// The list the edit lies in, when a rule's list is in its place: the header in the game's block is not the resource's own.
const List* replaced_list(Record& r, const Edit& e) {
    if (!in_a_list(r, e)) return nullptr;
    for (const List& l : lists_of(r)) {
        if (e.offset >= l.end || l.begin >= e.offset + e.size) continue;
        uint8_t head[16] = {}, own[16];
        const uintptr_t at = address_of(r, l.head, l.need);
        if (l.need > sizeof head || !at || !rd(at, head, l.need)) continue;
        std::memcpy(own, head, sizeof own);
        store_pristine(at, l.need, own);  // not the bytes': the offset of a list read() brought in is another one there
        if (std::memcmp(head, own, l.need) != 0) return &l;
    }
    return nullptr;
}
void warn_list_replaced(Record& r) {  // as warn_replaced, for edits in place
    for (const Edit& e : r.edits)
        if (const List* x = e.during ? replaced_list(r, e) : nullptr; x && r.warned.insert(x->name).second)
            LOGW("resource rules: %s: a field edit lies in the list '%s', which a data rule replaced: the game reads the rule's list, "
                 "so the edit has no effect there until the rule goes or the world ends",
                 key_text(r.key).c_str(), x->name.c_str());
}
void count_list_pins(Record& r) {
    r.list_pins = 0;
    for (const Edit& e : r.edits) r.list_pins += e.during && in_a_list(r, e);
}

// Takes the record's edits out of the block they lie in, or, when that is not the resource's any more, drops what the store kept for it.
// The record holds its edits on.
void leave_block(Record& r) {
    if (r.laid.empty()) return;
    std::string w;
    if (home_lives(r)) {
        std::vector<Edit> held = std::exchange(r.edits, {});
        if (!lay(r, false, &w)) LOGW("resource rules: %s: a field edit could not be taken back: %s", key_text(r.key).c_str(), w.c_str());
        r.edits = std::move(held);
        return;
    }
    for (const auto& [at, size] : r.watch) store_edits_forget(at, size);
    r.laid.clear();
}

// The served block takes the record's edits: it gives the bytes they were made on, and the game got it (not an override put while this
// world runs). false: it can't.
bool choose_block(Record& r, bool next = false) {
    const TType* type = resource_type(r.key.type);
    uintptr_t at = 0;
    size_t n = 0;
    std::vector<Source> lists;
    if (!type || !served_now(r.key, &at, &n) || g_late(r.key, next) || !gives(at, n, type, r.base, &lists)) return false;
    r.home = at, r.home_size = n, r.sources = std::move(lists);
    r.kept = g_block(r.key, at, n) == KILN_ASSETS_BLOCK_KILN;
    r.watch.assign(1, {at, n});
    for (const Source& s : r.sources) r.watch.emplace_back(s.addr, s.size);
    return true;
}

const char* const kOtherBlock =
    "another override of the resource is served, or the game has it at another place now: a field can be set again when that override "
    "goes, or in a world that starts with the bytes the earlier edits were set on";
void warn_other_block(Record& r) {
    if (r.warned.insert("block").second)
        LOGW("resource rules: %s: the game is served another block than the one the field edits lie in, so none is put into either: %s",
             key_text(r.key).c_str(), kOtherBlock);
}
void warn_other_bytes(Record& r) {
    if (r.warned.insert("bytes").second)
        LOGW("resource rules: %s: another mod's override of the whole resource came, changed or went, so the game is served other bytes "
             "than the ones the field edits were set on, and this world runs without the edits. They are back when the mod that set them "
             "is loaded again, or in a world that starts with the earlier bytes",
             key_text(r.key).c_str());
}

// The bytes read() gives for the record, where these spans changed.
void publish_spans(const KeyBytes& k, const Record& r, const std::vector<std::pair<uint32_t, uint32_t>>& spans) {
    std::lock_guard lock(g_clean_mu);
    const auto it = g_clean.find(k);
    if (it == g_clean.end() || it->second.size() != r.base.size()) {
        g_clean[k] = clean_of(r);
        return;
    }
    for (const auto& [at, size] : spans) std::memcpy(it->second.data() + at, r.base.data() + at, size);
    for (const Edit& e : r.edits)
        for (const auto& [at, size] : spans)
            if (e.offset < at + size && at < e.offset + e.size) {
                std::memcpy(it->second.data() + e.offset, e.bytes.data(), e.size);
                break;
            }
}

// put for a record in place, or a new one that can be. nullopt: a new one that can't (the served copy's path).
std::optional<KilnResult> put_in_place(const KeyBytes& kb, KilnOwner owner, const KilnAssetKey* key, const uint8_t* original, size_t len,
                                       const KilnResourceEdit* edits, size_t count, char* why, size_t why_cap) {
    auto it = g_records.find(kb);
    if (it != g_records.end() && !it->second.in_place) return std::nullopt;
    if (g_exit.load(std::memory_order_acquire)) return say(why, why_cap, "the game is closing"), KILN_ERR_UNAVAILABLE;
    std::string w;
    if (it != g_records.end() && (it->second.base.size() != len || (len && std::memcmp(it->second.base.data(), original, len) != 0))) {
        // put on other bytes than before: the edits so far go first
        table()->remove(it->second.owner, key, KILN_RESOURCE_RULES_FORGET);
        it = g_records.end();
    }
    const bool fresh = it == g_records.end();
    if (fresh) {
        Record r;
        r.key = *key, r.in_place = true;
        r.base.assign(original, original + len);
        if (!choose_block(r)) return std::nullopt;
        it = g_records.emplace(kb, std::move(r)).first;
    }
    Record& r = it->second;
    r.owner = owner;
    std::map<uint64_t, bool> known;
    for (const Edit& e : r.edits) known[e.id] = e.during;
    std::vector<Edit> next;
    std::vector<std::pair<uint32_t, uint32_t>> spans;
    bool adds = false;
    for (size_t i = 0; i < count; ++i) {
        Edit e;
        e.id = edits[i].id, e.offset = edits[i].offset, e.size = edits[i].size;
        e.bytes.assign(edits[i].bytes, edits[i].bytes + edits[i].size);
        const auto k = known.find(e.id);
        e.during = k != known.end() ? k->second : g_running && !g_under.count(e.id);  // an edit keeps its place
        if (k == known.end()) {
            adds = true;
            spans.emplace_back(e.offset, e.size);
            if (const List* x = g_running ? replaced_list(r, e) : nullptr) {
                say(why, why_cap, "the field lies in the list '" + x->name + "', which a data rule replaced: the game reads the rule's list, "
                                  "so an edit of the list the resource had changes nothing (change the rule's values with a data rule)");
                if (fresh) drop_record(it);  // after the text: the list is the record's
                return KILN_ERR_INVALID_ARGUMENT;
            }
        }
        next.push_back(std::move(e));
    }
    {
        std::set<uint64_t> now;
        for (const Edit& e : next) now.insert(e.id);
        for (const Edit& e : r.edits)
            if (!now.count(e.id)) spans.emplace_back(e.offset, e.size);
    }
    if (adds && !g_closed && !home_served(r)) {  // nothing changed
        uintptr_t at = 0;
        size_t n = 0;
        const bool gone = !served_now(*key, &at, &n);  // the mod that made it is unloaded: Overrides says so and does not throw
        if (!gone) warn_other_block(r);
        if (fresh) drop_record(it);
        return say(why, why_cap, gone ? kNotServed : kOtherBlock), gone ? KILN_ERR_NOT_FOUND : KILN_ERR_INVALID_ARGUMENT;
    }
    // false: the game has the resource elsewhere, so what is given back is in no block it reads
    const bool write = !g_closed && (adds || home_lives(r));
    std::vector<Edit> before = std::exchange(r.edits, std::move(next));
    if (write && !lay(r, false, &w)) {
        r.edits = std::move(before);
        if (fresh) return drop_record(it), std::nullopt;
        return say(why, why_cap, w), KILN_ERR_INTERNAL;
    }
    count_list_pins(r);
    publish_spans(kb, r, spans);
    follow(r);
    return KILN_OK;
}

// The edits of a record that is dropped to be put again: which of them lie under the rules of the world that runs.
void remember_places(const Record& r) {
    if (!g_running) return;
    for (const Edit& e : r.edits)
        if (!e.during) g_under.insert(e.id);
}

// forget: the resource's mod registered it again and the edits are put on what it registers now. A world that runs holds the block from
// before on, with the edits in it.
void remove_in_place(std::map<KeyBytes, Record>::iterator it, bool forget) {
    Record& r = it->second;
    if (forget) remember_places(r);
    if (!g_closed && !g_exit.load(std::memory_order_acquire)) {
        if (forget && g_running && r.kept && !home_served(r))
            for (const auto& [at, size] : r.watch) store_edits_forget(at, size);
        else leave_block(r);
    }
    publish_clean(it->first, nullptr);
    drop_record(it);
}

// A world begins: the edits lie in the block served now. The game may have it at another place than before (loaded again).
void begin_in_place(Record& r) {
    uintptr_t at = 0;
    size_t n = 0;
    std::string w;
    if (!served_now(r.key, &at, &n)) return;
    if (at != r.home || n != r.home_size) {
        Record was;  // where they lie so far
        was.key = r.key, was.base = r.base, was.home = r.home, was.home_size = r.home_size, was.kept = r.kept;
        was.sources = r.sources, was.watch = r.watch, was.laid = r.laid;
        if (!choose_block(r)) return warn_other_bytes(r);  // they stay where they are: that block may be served again
        leave_block(was);
        r.laid.clear();
        LOGD("resource rules: %s: the game has it at another place: its field edits are laid there", key_text(r.key).c_str());
    }
    if (!lay(r, true, &w)) LOGW("resource rules: %s: the field edits are not in this world: %s", key_text(r.key).c_str(), w.c_str());
}

// A world ends: the next one's registries read what is served when it starts, so a resource served as a copy takes its edits in place
// again, over the override it was copied from. Its record stays a copy when that one does not give the bytes the edits were made on, or
// lies over ours.
void copy_to_place(Record& r, const KilnAssetsApi* A) {
    uintptr_t at = 0;
    size_t n = 0;
    if (r.edits.empty() || !A->resource_remove || !served_now(r.key, &at, &n) || at != r.served || g_late(r.key, true)) return;
    A->resource_remove(r.owner, &r.key);
    Record p;
    p.key = r.key, p.owner = r.owner, p.base = r.base, p.edits = r.edits, p.in_place = true;
    std::string w;
    if (choose_block(p, true) && lay(p, false, &w)) r = std::move(p);
}

// ============================================================================================= the table =========

// The bytes `key` serves now, each list they refer to outside them read where it lies and put behind them, its offset corrected.
// pristine: what data rules wrote in them and in those lists goes back (read); else they are as served (copy). Leaf locks only.
// false + *why names the list that could not be read. Managed/Kiln.Api's ResourceCopy does what copy does, in C#.
KilnResult served_bytes(const KilnAssetKey* key, bool pristine, std::vector<uint8_t>* bytes, char* why, size_t why_cap) {
    const KilnAssetsApi* A = assets_api();
    if (!A || !A->resource_data) return say(why, why_cap, "kiln.assets is not here"), KILN_ERR_UNAVAILABLE;
    const TType* type = resource_type(key->type);
    if (!type) return say(why, why_cap, "its type is not in the game's reflection"), KILN_ERR_UNAVAILABLE;
    std::vector<uint8_t> before, after;
    std::string last_why;
    for (int attempt = 0; attempt < 3; ++attempt) {
        const void* p = nullptr;
        size_t n = 0;
        if (A->resource_data(key, &p, &n) != KILN_OK || !p) return KILN_ERR_NOT_FOUND;
        before.resize(n);
        if (n && !rd(reinterpret_cast<uintptr_t>(p), before.data(), n)) return KILN_ERR_NOT_FOUND;
        *bytes = before;
        if (pristine) store_pristine(reinterpret_cast<uintptr_t>(p), n, bytes->data());  // what rules wrote there goes back (a leaf lock)
        Walk w;
        w.out = bytes, w.own = n, w.mapped = n, w.home = reinterpret_cast<uintptr_t>(p), w.pristine = pristine;
        const bool walked = w.visit(type, 0, w.home, 0);
        const void* p2 = nullptr;
        size_t n2 = 0;
        bool stable = A->resource_data(key, &p2, &n2) == KILN_OK && p2 == p && n2 == n;
        if (stable && n) {
            after.resize(n);
            stable = rd(reinterpret_cast<uintptr_t>(p), after.data(), n) && std::memcmp(after.data(), before.data(), n) == 0;
        }
        if (!walked) {
            if (stable) return say(why, why_cap, w.why), KILN_ERR_INVALID_ARGUMENT;
            last_why = w.why;
            continue;
        }
        if (stable) return KILN_OK;
        last_why = "the resource changed while being read";
    }
    return say(why, why_cap, last_why.empty() ? "the resource changed while being read" : last_why), KILN_ERR_INVALID_ARGUMENT;
}

KilnResult give(const std::vector<uint8_t>& bytes, void* buffer, size_t capacity, size_t* out_len) {
    if (out_len) *out_len = bytes.size();
    if (capacity < bytes.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!bytes.empty()) std::memcpy(buffer, bytes.data(), bytes.size());
    return KILN_OK;
}

KilnResult KILN_CALL t_read(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap) {
    if (!key || (!buffer && capacity)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<uint8_t> bytes;
    bool found = false;
    {
        std::lock_guard lock(g_clean_mu);
        if (const auto it = g_clean.find(key_bytes(*key)); it != g_clean.end()) bytes = it->second, found = true;
    }
    if (!found)
        if (const KilnResult rc = served_bytes(key, true, &bytes, why, why_cap); rc != KILN_OK) return rc;
    return give(bytes, buffer, capacity, out_len);
}

// What the resource serves now, rules' values and edits in, made whole: the Gate's copy of another asset (33.22 copied the served
// bytes as they were; a list outside them now comes along instead of being read beside the copy).
KilnResult KILN_CALL t_copy(const KilnAssetKey* key, void* buffer, size_t capacity, size_t* out_len, char* why, size_t why_cap) {
    if (!key || (!buffer && capacity)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<uint8_t> bytes;
    if (const KilnResult rc = served_bytes(key, false, &bytes, why, why_cap); rc != KILN_OK) return rc;
    return give(bytes, buffer, capacity, out_len);
}

// Overrides' hold, put and remove take the store lock as a read does (content.cpp read_lock): a field edit took no store lock before
// 1.0, so the Gate's Content writes that wait on this thread (code_frontend.h) land at the next other taking or the step's end, as
// they did, not at each edit (a registry turn and a flush per edit, mid-step too).
void KILN_CALL t_hold() {
    const codefront::Look look;
    store_mutex().lock();
}
void KILN_CALL t_release() { store_mutex().unlock(); }
int KILN_CALL t_try_hold() { return store_mutex().try_lock() ? 1 : 0; }  // try_lock lands nothing
int KILN_CALL t_held() { return store_locked_here() ? 1 : 0; }
std::unique_lock<StoreMutex> quiet_lock() {
    const codefront::Look look;
    return std::unique_lock<StoreMutex>(store_mutex());
}

KilnResult KILN_CALL t_put(KilnOwner owner, const KilnAssetKey* key, const void* original, size_t len, const KilnResourceEdit* edits,
                           size_t count, char* why, size_t why_cap) {
    if (!key || !owner || (!original && len) || (!edits && count)) return KILN_ERR_INVALID_ARGUMENT;
    for (size_t i = 0; i < count; ++i)
        if (!edits[i].bytes || edits[i].offset > len || edits[i].size > len - edits[i].offset) return KILN_ERR_INVALID_ARGUMENT;
    const KilnAssetsApi* A = assets_api();
    if (!A || !A->resource_put || !A->resource_data) return say(why, why_cap, "kiln.assets is not here"), KILN_ERR_UNAVAILABLE;
    const TType* type = resource_type(key->type);
    if (!type) return say(why, why_cap, "its type is not in the game's reflection"), KILN_ERR_UNAVAILABLE;
    const auto lock = quiet_lock();
    const KeyBytes kb = key_bytes(*key);
    if (const auto rc = put_in_place(kb, owner, key, static_cast<const uint8_t*>(original), len, edits, count, why, why_cap)) return *rc;
    const auto it = g_records.find(kb);
    Record r = it != g_records.end() ? it->second : Record{};
    const bool fresh = it == g_records.end();
    if (fresh) {
        r.key = *key;
        if (g_running) {  // the block the game reads now is the one the rules write
            const void* p = nullptr;
            size_t n = 0;
            if (A->resource_data(key, &p, &n) == KILN_OK && p) r.home = reinterpret_cast<uintptr_t>(p), r.home_size = n;
        }
    }
    r.owner = owner;
    r.keep = false;
    r.base.assign(static_cast<const uint8_t*>(original), static_cast<const uint8_t*>(original) + len);
    r.sources = sources_of(r.home, r.home_size, type, r.base);
    std::vector<Edit> next;
    for (size_t i = 0; i < count; ++i) {
        Edit e;
        e.id = edits[i].id, e.offset = edits[i].offset, e.size = edits[i].size;
        e.bytes.assign(edits[i].bytes, edits[i].bytes + edits[i].size);
        e.during = g_running;
        if (g_under.count(e.id)) e.during = false;
        for (const Edit& old : r.edits)
            if (old.id == e.id) e.during = old.during;  // an edit keeps its place
        next.push_back(std::move(e));
    }
    std::set<uint64_t> known;
    for (const Edit& e : r.edits) known.insert(e.id);
    r.edits = std::move(next);
    Composition c;
    std::string w;
    if (!compose(r, type, &c, &w)) return say(why, why_cap, w), KILN_ERR_INVALID_ARGUMENT;
    for (const Edit& e : r.edits)
        if (const Replaced* x = known.count(e.id) ? nullptr : lies_in(c, e))
            return say(why, why_cap, "the field lies in the list '" + x->name + "', which a data rule replaced: the game reads the rule's list, "
                                     "so an edit of the list the resource had changes nothing (change the rule's values with a data rule)"),
                   KILN_ERR_INVALID_ARGUMENT;
    warn_replaced(r, c);
    const KilnResult rc = put_block(r, A, std::move(c), &w);
    if (rc != KILN_OK && !r.served) return say(why, why_cap, w), rc;  // nothing of ours was ever served: no record
    Record& kept = g_records[kb] = std::move(r);
    publish_clean(kb, &kept);
    follow(kept);
    if (rc != KILN_OK) say(why, why_cap, w);
    return rc;
}

KilnResult KILN_CALL t_remove(KilnOwner owner, const KilnAssetKey* key, uint32_t flags) {
    if (!key || !owner) return KILN_ERR_INVALID_ARGUMENT;
    const KilnAssetsApi* A = assets_api();
    if (!A || !A->resource_remove) return KILN_ERR_UNAVAILABLE;
    const auto lock = quiet_lock();
    const KeyBytes kb = key_bytes(*key);
    const auto it = g_records.find(kb);
    if (it != g_records.end() && it->second.in_place) return remove_in_place(it, flags & KILN_RESOURCE_RULES_FORGET), KILN_OK;
    if (it != g_records.end() && !(flags & KILN_RESOURCE_RULES_FORGET) && g_running && it->second.home &&
        it->second.ours.count(it->second.home)) {
        // the rules lie on a block of ours: without it the game would read the resource without them until the world ends
        Record& r = it->second;
        r.edits.clear();
        r.keep = true;
        const TType* type = resource_type(key->type);
        Composition c;
        std::string w;
        if (type && compose(r, type, &c, &w)) {
            if (put_block(r, A, std::move(c), &w) != KILN_OK)
                LOGW("resource rules: %s: served with its last edits until the world ends: %s", key_text(r.key).c_str(), w.c_str());
        } else {
            LOGW("resource rules: %s: served with its last edits until the world ends: %s", key_text(r.key).c_str(), w.c_str());
        }
        publish_clean(kb, &r);
        follow(r);
        return KILN_OK;
    }
    A->resource_remove(owner, key);
    if (it != g_records.end()) {
        if (flags & KILN_RESOURCE_RULES_FORGET) remember_places(it->second);
        drop_record(it);
    }
    publish_clean(kb, nullptr);
    return KILN_OK;
}

const KilnResourceRulesApi kTable = {{sizeof(KilnResourceRulesApi), KILN_RESOURCE_RULES_VERSION}, &t_read, &t_put, &t_remove, &t_copy,
                                     &t_hold, &t_release, &t_try_hold, &t_held};

}  // namespace

const KilnResourceRulesApi* table() { return &kTable; }

void world_begin() {
    std::lock_guard lock(store_mutex());
    if (g_exit.load(std::memory_order_acquire)) return;
    g_running = true, g_closed = false;
    const KilnAssetsApi* A = assets_api();
    for (auto& [k, r] : g_records) {
        if (r.in_place) {
            begin_in_place(r);
            follow(r);
            continue;
        }
        r.home = 0, r.home_size = 0;
        const void* p = nullptr;
        size_t n = 0;
        if (A && A->resource_data && A->resource_data(&r.key, &p, &n) == KILN_OK && p) r.home = reinterpret_cast<uintptr_t>(p), r.home_size = n;
        const TType* type = resource_type(r.key.type);
        r.sources = type ? sources_of(r.home, r.home_size, type, r.base) : std::vector<Source>{};
        r.watch.clear();
        if (r.home) r.watch.emplace_back(r.home, r.home_size);
        follow(r);
    }
}

// The block at addr will hold `want` once store_reset has put the slots' originals back: what is there now, each slot of the store
// in it as it was before its first layer. Under the store's lock.
bool reverts_to(uintptr_t addr, const std::vector<uint8_t>& want) {
    std::vector<uint8_t> b(want.size());
    if (b.empty() || !rd(addr, b.data(), b.size())) return false;
    store_originals(addr, b.size(), b.data());
    return b == want;
}

void world_end(bool revert) {
    std::lock_guard lock(store_mutex());
    if (!g_running) return;
    g_running = false;
    g_under.clear();
    const KilnAssetsApi* A = assets_api();
    store_edits_settle();  // in place, the edits made while it ran lie under the next world's rules
    for (auto it = g_records.begin(); it != g_records.end();) {
        Record& r = it->second;
        for (Edit& e : r.edits) e.during = false;  // all made before the next world
        if (!r.in_place && A) copy_to_place(r, A);
        if (r.in_place) {  // the block keeps the edits and store_reset takes the rules out of it, so nothing is served anew
            for (auto& [at, e] : r.laid) e.during = false;
            r.list_pins = 0;
            r.warned.clear();
            if (!revert && home_lives(r)) {  // store_reset writes nothing then
                store_revert_range(r.home, r.home_size);
                for (const Source& s : r.sources) store_revert_range(s.addr, s.size);
            }
            follow(r);
            ++it;
            continue;
        }
        if (r.edits.empty() || !A) {  // its last edit went while the world ran: the rules are gone with it
            if (A && A->resource_remove) A->resource_remove(r.owner, &r.key);
            publish_clean(it->first, nullptr);
            drop_record(it++);
            continue;
        }
        std::vector<uint8_t> clean = clean_of(r);
        // The block of ours the rules wrote into, served all world (no edit came while it ran) and served now (no put of ours went
        // under another owner's override meanwhile), as long as the bytes without rules: store_reset puts its bytes back (revert),
        // and they are the bytes without rules with every edit, so it is served on and no block is added per world.
        const void* now = nullptr;
        size_t now_n = 0;
        const bool ours_now = A->resource_data && A->resource_data(&r.key, &now, &now_n) == KILN_OK && reinterpret_cast<uintptr_t>(now) == r.served;
        const bool reuse = revert && ours_now && now_n == clean.size() && r.home && r.served == r.home && r.ours.count(r.home) &&
                           reverts_to(r.home, clean);
        r.home = 0, r.home_size = 0, r.keep = false;
        r.sources.clear();
        r.warned.clear();
        if (reuse) {
            r.composed = std::move(clean);
            r.heads.clear();
        } else {
            Composition c;
            c.bytes = std::move(clean);
            std::string why;
            bool under = false;
            if (put_block(r, A, std::move(c), &why, &under) == KILN_OK) {
            } else if (under) {  // put under another owner's override, which the game reads: served when that one goes
                LOGD("resource rules: %s: the bytes without rules are put under another override", key_text(r.key).c_str());
            } else {
                LOGW("resource rules: %s: the next world may read the rules' values of this one: %s", key_text(r.key).c_str(), why.c_str());
            }
        }
        r.watch.clear();
        follow(r);
        ++it;
    }
}

void world_over() {
    std::lock_guard lock(store_mutex());
    KilnBuildInfo info{};
    info.size = sizeof info;
    if (g_running || g_closed || !g_api || !g_api->build_info || g_api->build_info(&info) != KILN_OK || info.side != KILN_SIDE_SERVER) return;
    for (auto& [k, r] : g_records)
        if (r.in_place) leave_block(r);  // the edits are held on: laid again should a world begin
    g_closed = true;
}

void exit_begins() { g_exit.store(true, std::memory_order_release); }

Stats stats() {
    std::lock_guard lock(store_mutex());
    Stats s;
    s.follows = g_follows.load(), s.composed = g_composed.load(), s.in_place = g_in_place.load(), s.puts = g_puts.load();
    s.walks = g_walks.load();
    s.records = g_records.size();
    for (const auto& [k, r] : g_records) s.edits_in_place += r.in_place;
    s.following = !g_followed.empty();
    return s;
}

void reset_for_tests() {
    std::lock_guard lock(store_mutex());
    g_followed.clear();
    g_records.clear();
    g_under.clear();
    g_running = false, g_closed = false, g_exit = false;
    {
        std::lock_guard l(g_clean_mu);
        g_clean.clear();
    }
    g_follows = 0, g_composed = 0, g_in_place = 0, g_puts = 0, g_walks = 0;
    store_follow_flushes(nullptr);
}

}  // namespace kc::rr
