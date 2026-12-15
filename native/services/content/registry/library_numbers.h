// SPDX-License-Identifier: MIT
// Private, process-local reader for the managed host. Separate from the
// unchanged kiln.registry.declared v1 table. Never handed to an author.
#pragma once
#include "declared.h"

#include <cstring>

namespace kc::registry::declared {

struct NumberRow {
    uint64_t revision, contributor;
    int64_t value, minimum, maximum, fallback;
    uint32_t ops, applies, flags, length;
    char version[32];  // a.b.c, at most nine digits per component
};
// kiln-game-value: not a game value: Kiln's registry projection shared with NativeLibraryNumbers.Row.
static_assert(sizeof(NumberRow) == 96);

struct NumberReader {
    uint32_t size, revision, row_size, reserved;
    Host* context;
    void* (*attach)(Host*, const uint8_t*, uint32_t) noexcept;
    int32_t (*read)(void*, NumberRow*) noexcept;
    int32_t (*current)(void*, uint64_t) noexcept;
    void (*close)(void*) noexcept;
};

// Only attachment interprets names. The host owns each lease, releases it once,
// and excludes read/current while releasing. A reset invalidates outstanding leases.
inline NumberReader library_numbers(Host& host) {
    using Lease = std::shared_ptr<NumberView>;
    return {
        sizeof(NumberReader), 1, sizeof(NumberRow), 0, &host,
        [](Host* source, const uint8_t* bytes, uint32_t length) noexcept -> void* {
            if (!source || !bytes || !length || length > 4096) return nullptr;
            try {
                const auto fields = json::parse(bytes, bytes + length, nullptr, false);
                if (!fields.is_array() || fields.size() != 6) return nullptr;
                for (const auto& field : fields)
                    if (!field.is_string() || field.get_ref<const std::string&>().find('\0') != std::string::npos)
                        return nullptr;
                const auto& digest = fields[5].get_ref<const std::string&>();
                if (digest.size() != 64) return nullptr;
                auto view = source->watch_number({fields[0], fields[1], fields[2]}, fields[3], fields[4], digest);
                return view ? new Lease(std::move(view)) : nullptr;
            } catch (...) { return nullptr; }
        },
        [](void* handle, NumberRow* row) noexcept -> int32_t {
            if (!handle || !row) return 0;
            try {
                const auto state = (*static_cast<Lease*>(handle))->read();
                if (!state.revision || state.version.empty() || state.version.size() > sizeof(row->version)) return 0;
                *row = {state.revision, state.contributor, state.value, state.minimum, state.maximum, state.fallback,
                        uint32_t(state.ops), uint32_t(state.applies), uint32_t(state.accepted) | uint32_t(state.effective) << 1,
                        uint32_t(state.version.size()), {}};
                std::memcpy(row->version, state.version.data(), state.version.size());
                return 1;
            } catch (...) { return 0; }
        },
        [](void* handle, uint64_t revision) noexcept -> int32_t {
            return handle && (*static_cast<Lease*>(handle))->current(revision);
        },
        [](void* handle) noexcept { delete static_cast<Lease*>(handle); }
    };
}
}  // namespace kc::registry::declared
