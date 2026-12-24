// SPDX-License-Identifier: MIT
// kiln.content gamedata: the game's own reflection (TypeByHash records, layout in docs/re/content.md section 2) as a
// type graph. Unlike refl.cpp's flattener it keeps every kind (blob arrays, variants, optionals, strings), follows a
// struct's base chain (record +0x38 of a struct = its base: keen::impact::FloatImpactConfig -> ImpactConfig) and
// resolves field types lazily, so any resource can be walked in memory. Records are static data of the exe: the
// graph is built once per type and never freed.
#include <mutex>

#include "gamedata.h"

namespace kc::gd {

namespace {

std::recursive_mutex g_mu;
std::unordered_map<uintptr_t, std::unique_ptr<TType>> g_by_rec;
std::unordered_map<uint32_t, const TType*> g_by_hash;

// Lock-free open-addressed lookup tables for published, immutable TType* records.
// Writers only insert or resize while holding g_mu, AFTER the TType is completely populated:
//   - in-place insert uses release store on the slot; readers use acquire load;
//   - growth at 75% load factor allocates a 2x table, copies existing pointers into it privately,
//     and publishes the new table pointer via release store; old tables stay live forever (same
//     process-static lifetime as g_by_rec) so concurrent readers probing an older table never UAF.
#ifndef KC_GD_INITIAL_FAST_SLOTS
#define KC_GD_INITIAL_FAST_SLOTS (1u << 15)  // 32,768 slots (game has ~11.2k reflection types)
#endif

struct FastTable {
    size_t slots = 0;
    size_t mask = 0;
    std::unique_ptr<std::atomic<const TType*>[]> data;
    explicit FastTable(size_t n) : slots(n), mask(n - 1), data(std::make_unique<std::atomic<const TType*>[]>(n)) {
        for (size_t i = 0; i < n; ++i) data[i].store(nullptr, std::memory_order_relaxed);
    }
};
static_assert(std::atomic<const FastTable*>::is_always_lock_free, "FastTable pointer must be lock-free");
static_assert(std::atomic<const TType*>::is_always_lock_free, "TType pointer must be lock-free");

std::atomic<const FastTable*> g_hash_table{nullptr};
std::vector<std::unique_ptr<FastTable>> g_hash_tables;  // guarded by g_mu
size_t g_hash_fast_count = 0;                           // guarded by g_mu

std::atomic<const FastTable*> g_rec_table{nullptr};
std::vector<std::unique_ptr<FastTable>> g_rec_tables;   // guarded by g_mu
size_t g_rec_fast_count = 0;                            // guarded by g_mu

uint32_t mix32(uint32_t x) {
    x ^= x >> 16;
    x *= 0x85ebca6bu;
    x ^= x >> 13;
    x *= 0xc2b2ae35u;
    x ^= x >> 16;
    return x;
}

size_t mix_ptr(uintptr_t p) {
    uint64_t x = static_cast<uint64_t>(p);
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdull;
    x ^= x >> 33;
    x *= 0xc4ceb9fe1a85ec53ull;
    x ^= x >> 33;
    return static_cast<size_t>(x);
}

const TType* hash_fast_find(uint32_t hash) {
    const FastTable* tbl = g_hash_table.load(std::memory_order_acquire);
    if (!tbl) return nullptr;
    size_t idx = mix32(hash) & tbl->mask;
    for (size_t step = 0; step < tbl->slots; ++step) {
        const TType* t = tbl->data[idx].load(std::memory_order_acquire);
        if (!t) return nullptr;
        if (t->hash == hash) return t;
        idx = (idx + 1) & tbl->mask;
    }
    return nullptr;
}

void hash_fast_insert(const TType* raw) {
    if (!raw) return;
    auto put_into = [](FastTable& tbl, const TType* item, size_t* count, std::memory_order order) {
        size_t idx = mix32(item->hash) & tbl.mask;
        for (size_t step = 0; step < tbl.slots; ++step) {
            const TType* cur = tbl.data[idx].load(std::memory_order_relaxed);
            if (!cur) {
                tbl.data[idx].store(item, order);
                ++(*count);
                return;
            }
            if (cur->hash == item->hash) return;
            idx = (idx + 1) & tbl.mask;
        }
    };
    FastTable* cur = g_hash_tables.empty() ? nullptr : g_hash_tables.back().get();
    if (!cur || g_hash_fast_count >= (cur->slots * 3) / 4) {
        const size_t next_slots = cur ? cur->slots * 2 : static_cast<size_t>(KC_GD_INITIAL_FAST_SLOTS);
        auto next = std::make_unique<FastTable>(next_slots);
        size_t new_count = 0;
        if (cur) {
            for (size_t i = 0; i < cur->slots; ++i) {
                if (const TType* existing = cur->data[i].load(std::memory_order_relaxed))
                    put_into(*next, existing, &new_count, std::memory_order_relaxed);
            }
        }
        put_into(*next, raw, &new_count, std::memory_order_relaxed);
        const FastTable* pub = next.get();
        g_hash_tables.push_back(std::move(next));
        g_hash_fast_count = new_count;
        g_hash_table.store(pub, std::memory_order_release);
        return;
    }
    put_into(*cur, raw, &g_hash_fast_count, std::memory_order_release);
}

const TType* rec_fast_find(uintptr_t rec) {
    const FastTable* tbl = g_rec_table.load(std::memory_order_acquire);
    if (!tbl) return nullptr;
    size_t idx = mix_ptr(rec) & tbl->mask;
    for (size_t step = 0; step < tbl->slots; ++step) {
        const TType* t = tbl->data[idx].load(std::memory_order_acquire);
        if (!t) return nullptr;
        if (t->rec == rec) return t;
        idx = (idx + 1) & tbl->mask;
    }
    return nullptr;
}

void rec_fast_insert(const TType* raw) {
    if (!raw) return;
    auto put_into = [](FastTable& tbl, const TType* item, size_t* count, std::memory_order order) {
        size_t idx = mix_ptr(item->rec) & tbl.mask;
        for (size_t step = 0; step < tbl.slots; ++step) {
            const TType* cur = tbl.data[idx].load(std::memory_order_relaxed);
            if (!cur) {
                tbl.data[idx].store(item, order);
                ++(*count);
                return;
            }
            if (cur->rec == item->rec) return;
            idx = (idx + 1) & tbl.mask;
        }
    };
    FastTable* cur = g_rec_tables.empty() ? nullptr : g_rec_tables.back().get();
    if (!cur || g_rec_fast_count >= (cur->slots * 3) / 4) {
        const size_t next_slots = cur ? cur->slots * 2 : static_cast<size_t>(KC_GD_INITIAL_FAST_SLOTS);
        auto next = std::make_unique<FastTable>(next_slots);
        size_t new_count = 0;
        if (cur) {
            for (size_t i = 0; i < cur->slots; ++i) {
                if (const TType* existing = cur->data[i].load(std::memory_order_relaxed))
                    put_into(*next, existing, &new_count, std::memory_order_relaxed);
            }
        }
        put_into(*next, raw, &new_count, std::memory_order_relaxed);
        const FastTable* pub = next.get();
        g_rec_tables.push_back(std::move(next));
        g_rec_fast_count = new_count;
        g_rec_table.store(pub, std::memory_order_release);
        return;
    }
    put_into(*cur, raw, &g_rec_fast_count, std::memory_order_release);
}

std::string brief_of(const std::string& q) {
    // "keen::ecs::LifeTime" -> "LifeTime"; templates keep their arguments: "keen::BlobArray<keen::X>" -> "BlobArray<keen::X>"
    const size_t lt = q.find('<');
    const size_t end = lt == std::string::npos ? q.size() : lt;
    const size_t c = q.rfind("::", end);
    return c == std::string::npos ? q : q.substr(c + 2);
}

std::shared_ptr<EnumInfo> enum_of(uintptr_t rec, const std::string& name, uint32_t count) {
    auto en = std::make_shared<EnumInfo>();
    en->type = name;
    uintptr_t values = 0;
    if (!rdv(rec + E.type_enums, values) || !values || count > 4096) return en;
    for (uint32_t i = 0; i < count; ++i) {
        const uintptr_t e = values + static_cast<uintptr_t>(i) * E.enum_stride;
        uintptr_t np = 0;
        uint64_t nl = 0, v = 0;
        if (!rdv(e, np) || !rdv(e + 8, nl) || !rdv(e + E.enum_value, v)) break;
        en->values.emplace_back(read_text(np, nl), static_cast<int64_t>(v));
    }
    return en;
}

TType* load(uintptr_t rec);

// Own fields of one struct record.
bool own_fields(uintptr_t rec, uint32_t count, std::vector<TField>* out) {
    uintptr_t fields = 0;
    if (!rdv(rec + E.type_fields, fields) || (!fields && count)) return false;
    for (uint32_t i = 0; i < count && i < 4096; ++i) {
        const uintptr_t fr = fields + static_cast<uintptr_t>(i) * E.field_stride;
        uintptr_t np = 0, tp = 0;
        uint64_t nl = 0, off = 0;
        if (!rdv(fr, np) || !rdv(fr + 8, nl) || !rdv(fr + E.field_type, tp) || !rdv(fr + E.field_offset, off)) return false;
        TField f;
        f.name = read_text(np, nl);
        f.type_rec = tp;
        f.offset = static_cast<uint32_t>(off);
        if (!f.name.empty() && off < (1u << 24)) out->push_back(std::move(f));
    }
    return true;
}

TType* load(uintptr_t rec) {
    if (!rec) return nullptr;
    std::lock_guard lock(g_mu);
    if (auto it = g_by_rec.find(rec); it != g_by_rec.end()) return it->second.get();
    auto t = std::make_unique<TType>();
    uintptr_t qn = 0;
    uint64_t qlen = 0;
    uint32_t kind = 0;
    if (!rdv(rec + E.type_qname, qn) || !rdv(rec + E.type_qname + 8, qlen) || !rdv(rec + E.type_size, t->size) ||
        !rdv(rec + E.type_count, t->count) || !rdv(rec + E.type_kind, kind) || !rdv(rec + E.type_inner, t->inner_rec) ||
        !rdv(rec + E.type_hash, t->hash))
        return nullptr;
    t->rec = rec;
    t->kind = kind & 0xFF;
    t->name = read_text(qn, qlen);
    if (t->name.empty() || t->size >= (1u << 24) || t->count >= 100000) return nullptr;
    t->brief = brief_of(t->name);
    TType* raw = t.get();
    g_by_rec.emplace(rec, std::move(t));  // before recursing: a struct may reach itself through a blob array
    g_by_hash.emplace(raw->hash, raw);
    if (raw->kind == K_ENUM) raw->en = enum_of(rec, raw->name, raw->count);
    if (raw->kind >= K_BM8 && raw->kind <= K_BM64 && raw->inner_rec) {
        const TType* fe = load(raw->inner_rec);
        if (fe && fe->kind == K_ENUM) raw->en = fe->en;
    }
    if (raw->kind == K_STRUCT) {
        // base chain first (bases are structs whose fields sit at their own offsets inside the derived one)
        std::vector<uintptr_t> chain;
        for (uintptr_t b = raw->inner_rec; b && chain.size() < 16; ) {
            uint32_t bk = 0, bc = 0;
            uintptr_t bi = 0;
            if (!rdv(b + E.type_kind, bk) || (bk & 0xFF) != K_STRUCT || !rdv(b + E.type_count, bc) || !rdv(b + E.type_inner, bi))
                break;
            chain.push_back(b);
            b = bi;
        }
        auto rollback = [&]() {
            if (auto hit = g_by_hash.find(raw->hash); hit != g_by_hash.end() && hit->second == raw) g_by_hash.erase(hit);
            g_by_rec.erase(rec);
            return static_cast<TType*>(nullptr);
        };
        for (auto it = chain.rbegin(); it != chain.rend(); ++it) {
            uint32_t bc = 0;
            if (!rdv(*it + E.type_count, bc) || !own_fields(*it, bc, &raw->fields)) return rollback();
        }
        if (!own_fields(rec, raw->count, &raw->fields)) return rollback();
    }
    // Publish to lock-free lookup tables only after raw is fully initialized and immutable.
    rec_fast_insert(raw);
    hash_fast_insert(raw);
    return raw;
}

}  // namespace

const TType* TField::type() const {
    if (const TType* p = cached_type.ptr.load(std::memory_order_acquire)) return p;
    if (!type_rec) return nullptr;
    const TType* p = type_at(type_rec);
    if (p) cached_type.ptr.store(p, std::memory_order_release);
    return p;
}

const TType* TType::inner() const {
    if (const TType* p = cached_inner.ptr.load(std::memory_order_acquire)) return p;
    if (!inner_rec) return nullptr;
    const TType* p = type_at(inner_rec);
    if (p) cached_inner.ptr.store(p, std::memory_order_release);
    return p;
}

const TType* TType::resolved() const {
    if (kind != K_TYPEDEF) return this;
    if (const TType* p = cached_resolved.ptr.load(std::memory_order_acquire)) return p;
    const TType* t = this;
    for (int i = 0; i < 12 && t && t->kind == K_TYPEDEF; ++i) t = t->inner();
    const TType* r = t && t->kind != K_TYPEDEF ? t : nullptr;
    if (r) cached_resolved.ptr.store(r, std::memory_order_release);
    return r;
}

const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    const std::string l = lower(n);
    for (const TField& f : fields)
        if (lower(f.name) == l) return &f;
    return nullptr;
}

const TType* type_at(uintptr_t rec) {
    if (!rec) return nullptr;
    if (const TType* t = rec_fast_find(rec)) return t;
    return load(rec);
}

const TType* type_hash(uint32_t hash) {
    if (const TType* t = hash_fast_find(hash)) return t;
    {
        std::lock_guard lock(g_mu);
        if (auto it = g_by_hash.find(hash); it != g_by_hash.end()) return it->second;
    }
    const uintptr_t rec = type_by_hash(hash);
    const TType* t = load(rec);
    return t && t->hash == hash ? t : nullptr;
}

const TType* type_named(const std::string& qname) { return type_hash(fnv1a(qname)); }

}  // namespace kc::gd
