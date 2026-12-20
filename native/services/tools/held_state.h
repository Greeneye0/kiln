// SPDX-License-Identifier: MIT
#pragma once
#include <array>
#include <cstdint>
#include <cstddef>
#include <cstring>
namespace kiln::tools {
// A reader copies complete component bytes into caller-owned storage. The production reader is used only
// during the client world's Post, never from an arbitrary selector/renderer hook.
struct HeldComponents {
    virtual ~HeldComponents()=default;
    virtual bool snapshot(uint32_t entity,uint32_t hash,void* out,size_t size)=0;
};
using HeldSelection=std::array<uint8_t,216>;
inline uint32_t held_u32(const uint8_t* bytes,size_t at) {uint32_t value;std::memcpy(&value,bytes+at,4);return value;}
// The game's MainHand item. true with `out` (0: nothing held: no action item, no actionbar choice, no inventory there or an
// empty stack); false when a component could not be read or the selection changed while it was read.
inline bool read_held_item_checked(HeldComponents& source,uint32_t actor,size_t actionbar_offset,uint32_t& out) {
    out=0;
    if(!actor)return false;
    HeldSelection selection{},again{};
    if(actionbar_offset>=selection.size()||!source.snapshot(actor,0x34bc3e2fu,selection.data(),selection.size()))return false;
    const uint32_t action=held_u32(selection.data(),0xb0);
    if(action){out=action;return true;} // Native MainHand resolver: the action's cached item id wins, not merely slotId.
    const uint8_t index=selection[actionbar_offset];if(index>=16)return true;
    const uint32_t inventory=held_u32(selection.data(),0xa0+4*(index>>3));if(!inventory)return true;
    std::array<uint8_t,96> stacks{};
    if(!source.snapshot(inventory,0xb19528a9u,stacks.data(),stacks.size())||
       !source.snapshot(actor,0x34bc3e2fu,again.data(),again.size())||selection!=again)return false;
    const size_t offset=12*(index&7);
    out=held_u32(stacks.data(),offset+4)?held_u32(stacks.data(),offset):0;return true;
}
// 0 for nothing held and for a read that failed alike (the client observer's selector admission needs no difference).
inline uint32_t read_held_item(HeldComponents& source,uint32_t actor,size_t actionbar_offset) {
    uint32_t item=0;return read_held_item_checked(source,actor,actionbar_offset,item)?item:0;
}
} // namespace kiln::tools
