// SPDX-License-Identifier: MIT
// kiln.content gamedata: the deep copy of one reflected value from one resource's bytes into another's (gamedata_bootstruct.cpp:
// "copyComponents"; gamedata_clones.cpp: a sequence clone's "addEvents").
#pragma once

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "gamedata.h"

namespace kc::gd {

inline size_t copy_align16(size_t n) { return (n + 15) & ~size_t(15); }

// The deep copy of copyComponents and of a sequence clone's added events: a value of a reflected type from the source's
// bytes into the copy. The value's own bytes are copied by the caller; fix() then gives every list, string, optional and
// variant inside it a copy of its data behind the copy (16-aligned, as append and addComponents place theirs) and points it
// there. Every read of the source is checked against its length; a kind it cannot copy (the editor's Ds* kinds, an unknown
// variant type) is refused, never guessed.
struct Copier {
    const uint8_t* src = nullptr;
    size_t src_len = 0;
    std::vector<uint8_t>* dst = nullptr;
    std::string* err = nullptr;
    size_t* budget = nullptr;  // bytes every copy of one call may still add, padding included (shared: the resource's cap)
    const char* noun = "template";  // what the source is, in messages ("sequence" for added events)

    template <class T>
    bool rd(int64_t at, T* v) const {
        if (at < 0 || static_cast<uint64_t>(at) + sizeof(T) > src_len) return false;
        std::memcpy(v, src + at, sizeof(T));
        return true;
    }
    bool fail(const std::string& why) { return *err = why, false; }
    // every write lies inside the bytes placed for the value it belongs to (`end`: where they end), never in the copy's
    // other data and never past it: a reflected layout that does not fit its bytes is refused
    template <class T>
    bool wr(size_t at, T v, size_t end) {
        if (end > dst->size() || at > end || end - at < sizeof(T)) return fail("a member lies outside the bytes copied for it (its type is larger than its data)");
        std::memcpy(dst->data() + at, &v, sizeof(T));
        return true;
    }
    // n bytes of the source at `from`, behind the copy; *at: where they are now
    bool place(int64_t from, size_t n, size_t* at, const std::string& what) {
        if (from < 0 || static_cast<uint64_t>(from) + n > src_len) return fail(what + " lies outside the source " + noun + "'s bytes");
        // what the copy grows by, its alignment included, is counted before anything is allocated
        const size_t start = copy_align16(dst->size());
        if (n > *budget || start - dst->size() > *budget - n) return fail(what + " is too large to copy: the patched " + noun + " would be over its size cap");
        const size_t end = copy_align16(start + n + 1);  // one zero byte behind it at least (a string's terminator)
        if (end - dst->size() > *budget) return fail(what + " is too large to copy: the patched " + noun + " would be over its size cap");
        *budget -= end - dst->size();
        *at = start;
        dst->resize(end, 0);
        if (n) std::memcpy(dst->data() + *at, src + from, n);
        return true;
    }
    // the value of type t at source offset `from`, already copied to `to`; its bytes there end at `end`
    bool fix(const TType* t, int64_t from, size_t to, size_t end, int depth) {
        const TType* r = t ? t->resolved() : nullptr;
        if (!r) return fail("a member of a type the game's reflection does not name");
        if (depth > 32) return fail(r->name + " is nested too deep to copy");
        if (to > end || end - to < r->size) return fail(r->name + ": a member lies outside the bytes copied for it (its type is larger than its data)");
        const uint32_t k = r->kind;
        if ((k >= K_BOOL && k <= K_BM64) || k == K_REF || k == K_GUID) return true;  // plain bytes
        switch (k) {
            case K_STRUCT:
                for (const TField& f : r->fields) {
                    const TType* ft = f.type();
                    if (!ft) return fail(r->name + "." + f.name + " has a type the game's reflection does not name");
                    if (!fix(ft, from + f.offset, to + f.offset, end, depth + 1)) return false;
                }
                return true;
            case K_ARRAY: {
                const TType* el = r->inner() ? r->inner()->resolved() : nullptr;
                if (!el) return fail(r->name + ": its element type is not known");
                const uint32_t es = el->size ? el->size : (r->count ? r->size / r->count : 0);
                if (r->count && !es) return fail(r->name + ": the size of its elements is not known");
                if (r->count > 65536) return fail(r->name + " has too many elements to copy");  // never a tail left pointing at the source
                for (uint32_t i = 0; i < r->count; ++i)
                    if (!fix(el, from + int64_t{i} * es, to + size_t{i} * es, std::min(end, to + size_t{i + 1} * es), depth + 1)) return false;
                return true;
            }
            case K_BLOBARRAY: {
                int32_t rel = 0;
                uint32_t count = 0;
                if (!rd(from, &rel) || !rd(from + 4, &count)) return fail(r->name + " lies outside the source " + noun + "'s bytes");
                if (!rel || !count) return wr<int32_t>(to, 0, end) && wr<uint32_t>(to + sizeof(int32_t), 0, end);  // empty: nothing to point at
                const TType* el = r->inner() ? r->inner()->resolved() : nullptr;
                if (!el) return fail(r->name + ": its element type is not known");
                if (!el->size) return fail(r->name + ": the size of its elements is not known");
                if (count > 1000000) return fail(r->name + " has too many elements to copy");
                const size_t es = el->size;
                const int64_t data = from + rel;
                size_t at = 0;
                if (!place(data, count * es, &at, r->name)) return false;
                if (!wr<int32_t>(to, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(to)), end)) return false;
                for (uint32_t i = 0; i < count; ++i)
                    if (!fix(el, data + int64_t{i} * static_cast<int64_t>(es), at + size_t{i} * es, at + size_t{i + 1} * es, depth + 1)) return false;
                return true;
            }
            case K_BLOBSTRING: {
                int32_t rel = 0;
                uint32_t len = 0;
                if (!rd(from, &rel) || !rd(from + 4, &len)) return fail(r->name + " lies outside the source " + noun + "'s bytes");
                if (!rel || !len) return wr<int32_t>(to, 0, end) && wr<uint32_t>(to + sizeof(int32_t), 0, end);
                if (len > (1u << 20)) return fail("a string of " + std::to_string(len) + " bytes is too long to copy");
                size_t at = 0;
                if (!place(from + rel, len, &at, "a string")) return false;
                return wr<int32_t>(to, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(to)), end);
            }
            case K_BLOBOPT: {
                int32_t rel = 0;
                if (!rd(from, &rel)) return fail(r->name + " lies outside the source " + noun + "'s bytes");
                if (!rel) return true;
                const TType* in = r->inner() ? r->inner()->resolved() : nullptr;
                if (!in || !in->size) return fail(r->name + ": its value's type is not known");
                size_t at = 0;
                if (!place(from + rel, in->size, &at, r->name)) return false;
                if (!wr<int32_t>(to, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(to)), end)) return false;
                return fix(in, from + rel, at, at + in->size, depth + 1);
            }
            case K_BLOBVAR: {
                uint32_t hash = 0, size = 0;
                int32_t rel = 0;
                if (!rd(from, &hash) || !rd(from + 4, &rel) || !rd(from + 8, &size)) return fail(r->name + " lies outside the source " + noun + "'s bytes");
                if (!hash) return true;
                if (!size) return wr<int32_t>(to + sizeof(int32_t), 0, end);
                if (!rel) return fail(r->name + " has no payload offset");
                const TType* vt = type_hash(hash);
                if (!vt && size) return fail(r->name + " holds a type the game's reflection does not name");
                if (size > (16u << 20)) return fail(r->name + " is too large to copy");
                const TType* vr = vt ? vt->resolved() : nullptr;
                if (size && (!vr || size < vr->size))
                    return fail(r->name + " holds a " + (vr ? vr->name : std::string("value")) + " of " + std::to_string(size) + " bytes, smaller than its type");
                const int64_t data = from + 4 + rel;
                size_t at = 0;
                if (!place(data, size, &at, r->name)) return false;
                if (!wr<int32_t>(to + 4, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(to + 4)), end)) return false;
                return !vt || !size || fix(vt, data, at, at + size, depth + 1);
            }
            default: {
                char kind[16];
                std::snprintf(kind, sizeof kind, "0x%02x", k);
                return fail(r->name + " is of a kind (" + kind + ") a component copy does not take");
            }
        }
    }
};

}  // namespace kc::gd
