// SPDX-License-Identifier: MIT
#pragma once

#include "../../core/abi/services/kiln_types.h"
#include "../../core/abi/services/kiln_world.h"

namespace labbot {

inline const char* input_service_error(const KilnTypesApi* types, const KilnWorldApi* world) {
    if (!types || types->header.size < offsetof(KilnTypesApi, type_field) + sizeof(types->type_field) ||
        !types->type_by_name || !types->type_info || !types->type_field)
        return "kiln.types cannot resolve input fields";
    if (!world || world->header.size < offsetof(KilnWorldApi, component) + sizeof(world->component) ||
        !world->component_hash || !world->component)
        return "kiln.world cannot read input components";
    return nullptr;
}

inline KilnHandle subscribe_drive(const KilnApi* api, KilnOwner owner, KilnTickFn pre) {
    KilnHandle handle = 0;
    if (!api->subscribe_tick || api->subscribe_tick(owner, KILN_TICK_PRE, pre, nullptr, &handle) != KILN_OK) return 0;
    return handle;
}

}  // namespace labbot
