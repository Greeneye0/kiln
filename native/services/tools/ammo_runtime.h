// SPDX-License-Identifier: MIT
#pragma once
#include "catalog_layout.h"
#include "component_layout.h"
#include "ammo_list.h"
#include "ammo_trace.h"
#include <memory>
namespace { namespace ammo {
struct Publication;
struct Frame {
    uint32_t selected[2]{};
    std::shared_ptr<const Publication> publication[2];
    bool rebuild[2]{};
    kiln::tools::AmmoCursor entry[2]{}; // the pick trace's cursor at the build's entry (only while it is on)
    bool full{}; // a build of every group (currentOnly 0): the HUD's first state, the one the selection input reads
    Frame(kiln::tools::SelectorGroup*,void*,uint8_t);
    ~Frame();
};
void after(Frame&,kiln::tools::SelectorGroup*,void*);
void observe(const Frame&,kiln::tools::SelectorGroup*,void*) noexcept;
KilnResult KILN_CALL list(uint32_t,KilnUiAmmoList*);
void retire(KilnOwner);
void stop();
bool start();
bool available();
bool failed();
bool legacy_layout();
void reset_layout();
kiln::tools::SelectorGroup* group_at(kiln::tools::SelectorGroup*,unsigned);
size_t selected_offset();
size_t valid_offset();
size_t held_info_offset();
extern const KilnUiAmmoApi table;
} }
