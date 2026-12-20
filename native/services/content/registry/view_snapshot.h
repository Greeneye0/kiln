// SPDX-License-Identifier: MIT
#pragma once

#include <concepts>
#include <cstdint>
#include <mutex>

#include "../../../core/src/services/boot_gamedata.h"
#include "../resource_read.h"
#include "view_service.h"

namespace kc::registry::views {

struct ResourceSpan {
    const void* data = nullptr;
    size_t size = 0;
    bool operator==(const ResourceSpan&) const = default;
};

namespace detail {

// Encode the decoded values unambiguously without holding a second copy of the prefix. The
// encoding is local to this process and preserves numeric types and floating point bits.
class ValueDigest {
public:
    void add(const json& value) {
        bytes(value.type());
        switch (value.type()) {
            case json::value_t::object:
                bytes(value.size());
                for (auto i = value.begin(); i != value.end(); ++i) {
                    string(i.key());
                    add(i.value());
                }
                break;
            case json::value_t::array:
                bytes(value.size());
                for (const auto& child : value) add(child);
                break;
            case json::value_t::string: string(value.get_ref<const json::string_t&>()); break;
            case json::value_t::boolean: bytes(value.get<json::boolean_t>()); break;
            case json::value_t::number_integer: bytes(value.get<json::number_integer_t>()); break;
            case json::value_t::number_unsigned: bytes(value.get<json::number_unsigned_t>()); break;
            case json::value_t::number_float: bytes(value.get<json::number_float_t>()); break;
            case json::value_t::binary: {
                const auto& data = value.get_binary();
                bytes(data.size());
                bytes(data.has_subtype());
                if (data.has_subtype()) bytes(data.subtype());
                hash_.update(data.data(), data.size());
                break;
            }
            case json::value_t::discarded:
            case json::value_t::null: break;
        }
    }
    auto finish() { return hash_.final(); }

private:
    template <class T>
    void bytes(T value) { hash_.update(&value, sizeof value); }

    void string(const std::string& value) {
        bytes(value.size());
        hash_.update(value);
    }

    kiln::boot_gd::Sha256 hash_;
};

}  // namespace detail

// Decode only the requested values. Conversion runs outside the store lock because converting
// a reference can take another view's listing lock. Before resuming, re-borrow the resource so
// the walk cannot keep reading a displaced span. Verify the decoded prefix and its stopping
// condition in one store hold to catch in-place edits that interleaved with conversion.
// A mutex that counts its acquisitions (StoreMutex::acquisitions) skips that second walk when no
// other thread took the lock between this read's holds: every writer of the store holds it, so the
// values are one snapshot, as the copy made under the lock was, and no hold lasts the whole list
// (review of Codex R5-08: 2,000 values held the lock 0.12 ms in the second walk, 20,000 1.2 ms).
template <class Mutex, class Borrow, class Decode>
StreamResult stream_resource(Mutex& mutex, const Borrow& borrow, const std::string& type, const Decode& decode, const Each& each,
                             json* out, bool* listed, std::string* why, Budget* budget) {
    struct Read {
        json other;
        std::string why;
        Budget guard;
        detail::ValueDigest values;
        size_t count = 0;
        bool listed = false;
        bool ok = false;
    };
    const auto walk = [&](ResourceSpan span, Read& read, const Each& emit) {
        const gd::ResourceReadScope bounds(span.data, span.size, &gd::config_add_bytes);  // and the configs a pack added to it
        rbytes::Node root;
        read.ok = rbytes::root(span.data, span.size, type, &root, &read.why) &&
                  decode(root, emit, &read.other, &read.listed, &read.why, budget ? &read.guard : nullptr);
    };
    const Budget initial = budget ? *budget : Budget{};
    Read observed;
    observed.guard = initial;
    std::unique_lock lock(mutex);
    const ResourceSpan source = borrow(why);
    if (!source.data) return StreamResult::Failed;

    constexpr bool counted = requires(const Mutex& m) { { m.acquisitions() } -> std::convertible_to<uint64_t>; };
    uint64_t taken = 0;
    bool shared = !counted;  // another thread may have held the lock between this read's holds
    if constexpr (counted) taken = mutex.acquisitions();
    bool changed = false, stopped = false;
    walk(source, observed, [&](json&& value) {
        ++observed.count;
        lock.unlock();
        {
            const gd::ResourceReadScope unbounded(nullptr, 0);
            observed.values.add(value);
            stopped = !each(std::move(value));
        }
        lock.lock();
        if constexpr (counted) {
            const uint64_t now = mutex.acquisitions();
            shared = shared || now != taken + 1;  // a nested hold (the thread had it already) counts none: shared too
            taken = now;
        }
        std::string ignored;
        changed = source != borrow(&ignored);
        return !stopped && !changed;
    });
    if (changed) return StreamResult::Changed;

    if (observed.count && shared) {
        Read verified;
        verified.guard = initial;
        std::string ignored;
        const ResourceSpan current = borrow(&ignored);
        if (source != current) return StreamResult::Changed;
        walk(current, verified, [&](json&& value) {
            if (++verified.count > observed.count) return false;
            verified.values.add(value);
            return !stopped || verified.count < observed.count;
        });
        if (observed.ok != verified.ok || observed.listed != verified.listed || observed.why != verified.why ||
            observed.guard.left != verified.guard.left || observed.guard.over != verified.guard.over ||
            observed.count != verified.count)
            return StreamResult::Changed;
        observed.values.add(observed.other);
        verified.values.add(verified.other);
        if (observed.values.finish() != verified.values.finish()) return StreamResult::Changed;
    }

    lock.unlock();
    *out = std::move(observed.other);
    *listed = observed.listed;
    *why = std::move(observed.why);
    if (budget) *budget = observed.guard;
    return observed.ok ? StreamResult::Ok : StreamResult::Failed;
}

}  // namespace kc::registry::views
