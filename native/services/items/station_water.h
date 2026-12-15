// SPDX-License-Identifier: MIT
// Resolve the boot balancing table through the same loaded-resource view as Items.Fuel.
// No game pointers survive a call. A station listing may visit many recipes in the same step.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>
#include "services/kiln_assets.h"
#include "services/kiln_types.h"

namespace kitems::stations {

struct WaterChargeScale {
    static constexpr uint32_t stock = 64;
    uint32_t generation = 0;
    uint64_t tried_step = 0;
    uint32_t units = 0;
    bool tried = false;

    static uint32_t read(const KilnTypesApi* types, const KilnAssetsApi* assets, KilnOwner owner) {
        if (!types || types->header.size < offsetof(KilnTypesApi, type_field) + sizeof(types->type_field) ||
            !types->type_by_name || !types->type_info || !types->type_field || !assets ||
            assets->header.size < offsetof(KilnAssetsApi, loaded_list) + sizeof(assets->loaded_list) ||
            !assets->loaded_list || !assets->loaded_snapshot) return 0;
        constexpr char table[] = "keen::BalancingTable";
        const auto* type = types->type_by_name({table, sizeof(table) - 1});
        KilnTypeInfo ti{};
        ti.size = sizeof ti;
        if (!type || types->type_info(type, &ti) != KILN_OK || ti.kind != KILN_TYPE_STRUCT ||
            ti.type_size < sizeof(uint32_t) || ti.type_size > 1024 * 1024) return 0;
        constexpr char member[] = "waterChargeAmount";
        for (uint32_t i = 0; i < ti.field_count; ++i) {
            KilnTypeField f{};
            if (types->type_field(type, i, &f) != KILN_OK || !f.name.ptr || f.name.len != sizeof(member) - 1 ||
                std::memcmp(f.name.ptr, member, sizeof(member) - 1)) continue;
            KilnTypeInfo child{};
            child.size = sizeof child;
            if (!f.type || types->type_info(f.type, &child) != KILN_OK || child.kind != KILN_TYPE_U32 ||
                child.type_size != sizeof(uint32_t) || f.offset > ti.type_size - sizeof(uint32_t)) return 0;
            KilnAssetKey key{};
            KilnLoadedInfo info{};
            info.size = sizeof info;
            size_t n = 0;
            if (assets->loaded_list(owner, ti.hash, &key, 1, &n, &info) != KILN_OK || n != 1) return 0;
            // The resource includes trailing arrays beyond the reflected fixed-size struct.
            if (assets->loaded_snapshot(owner, &key, nullptr, 0, &n, &info) != KILN_ERR_BUFFER_TOO_SMALL ||
                n < ti.type_size || n > 1024 * 1024) return 0;
            std::vector<unsigned char> bytes(n);
            if (assets->loaded_snapshot(owner, &key, bytes.data(), bytes.size(), &n, &info) != KILN_OK ||
                n != bytes.size()) return 0;
            uint32_t amount = 0;
            std::memcpy(&amount, bytes.data() + f.offset, sizeof amount);
            return amount;
        }
        return 0;
    }

    // The supported scale changes at boot. Legacy profiles without loaded reads keep stock behaviour.
    // Retry a failed read only on a later step. Never use a previous world's result.
    template<class Read>
    uint32_t get(uint32_t world_generation, uint64_t step, Read load) {
        if (!tried || generation != world_generation || (!units && tried_step != step)) {
            generation = world_generation;
            tried_step = step;
            tried = true;
            units = load();
        }
        return units ? units : stock;
    }
};

}  // namespace kitems::stations
