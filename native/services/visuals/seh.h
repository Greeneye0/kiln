// SPDX-License-Identifier: MIT
#ifndef KILN_VISUALS_SEH_H
#define KILN_VISUALS_SEH_H

#include <cstddef>
#include <cstdint>
#include <type_traits>

namespace kvis::seh {

struct CreateEntityComp {
    uint32_t    hash;
    uint32_t    flags;
    const void* data;
    uint64_t    size;
};
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (24-byte SpawnComponent stride)
static_assert(sizeof(CreateEntityComp) == 24, "CreateEntityComp must match engine 24-byte SpawnComponent");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (SpawnComponent.data at +8)
static_assert(offsetof(CreateEntityComp, data) == 8, "CreateEntityComp::data at +8");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (SpawnComponent.size at +16)
static_assert(offsetof(CreateEntityComp, size) == 16, "CreateEntityComp::size at +16");

struct CreateEntitySpec {
    uint32_t                parent_entity_id;
    uint8_t                 template_guid[16];
    uint32_t                pad0;
    const CreateEntityComp* comps;
    uint64_t                comp_count;
    uint16_t                pad1;
    uint16_t                flags_2a;
    uint8_t                 flag_2c;
    uint8_t                 pad2[3];
};
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (48-byte CreateEntitySpec)
static_assert(sizeof(CreateEntitySpec) == 48, "CreateEntitySpec must match engine 48-byte spec");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (CreateEntitySpec.template_guid at +4)
static_assert(offsetof(CreateEntitySpec, template_guid) == 4, "template_guid at +4");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (CreateEntitySpec.comps at +0x18)
static_assert(offsetof(CreateEntitySpec, comps) == 0x18, "comps at +0x18");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (CreateEntitySpec.comp_count at +0x20)
static_assert(offsetof(CreateEntitySpec, comp_count) == 0x20, "comp_count at +0x20");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (CreateEntitySpec.flags_2a at +0x2a)
static_assert(offsetof(CreateEntitySpec, flags_2a) == 0x2a, "flags_2a at +0x2a");
// kiln-game-value: sigdb @items/CommandCreateEntity.fields (CreateEntitySpec.flag_2c at +0x2c)
static_assert(offsetof(CreateEntitySpec, flag_2c) == 0x2c, "flag_2c at +0x2c");

bool copy_in(uintptr_t addr, void* dst, size_t n);
bool copy_out(uintptr_t addr, const void* src, size_t n);

// What a guarded call died of: the exception, and the instruction it came from.
struct Fault {
    uint32_t  code = 0;
    uintptr_t at = 0;
};
// Runs fn(ctx); false when it faulted, with what in `fault`. Everything that calls the game while a lock or a published
// table is held goes through here: kiln.world's own guard unwinds past both.
bool run_guarded(void (*fn)(void*), void* ctx, Fault* fault = nullptr);

template <class F>
inline bool guarded(F&& f, Fault* fault = nullptr) {
    return run_guarded([](void* ctx) { (*static_cast<std::remove_reference_t<F>*>(ctx))(); }, &f, fault);
}

} // namespace kvis::seh

#endif // KILN_VISUALS_SEH_H
