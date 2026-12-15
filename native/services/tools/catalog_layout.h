// SPDX-License-Identifier: MIT
// gate: binder tools (ammunition catalog's captured data offsets; no hook installation)
#pragma once
#include "kiln_api.h"
#include <cstdint>
#include <cstring>
#include <limits>
namespace kiln::tools {
// No historical-layout defaults. The core's feature reason wins over a later layout refusal.
inline bool ammo_reader_offset(const KilnApi* api,const char* name,int64_t& out) {
    return api&&api->constant&&api->constant({name,std::strlen(name)},&out)==KILN_OK&&
        out>=0&&out<=(std::numeric_limits<int32_t>::max)();
}
struct AmmoCatalogLayout {int64_t registry,map,capacity,count,bits,keys,values,category,subtype,ammo,first,second;};
inline bool ammo_catalog_layout(const KilnApi* api,AmmoCatalogLayout& out) {
    if(!api||!api->feature||!api->feature({"ui.ammo.catalog",15}))return false;
    AmmoCatalogLayout next{};
    if(!ammo_reader_offset(api,"ui/ammo.catalog_registry",next.registry)||
       !ammo_reader_offset(api,"ui/ammo.catalog_map",next.map)||
       !ammo_reader_offset(api,"ui/ammo.catalog_capacity",next.capacity)||
       !ammo_reader_offset(api,"ui/ammo.catalog_count",next.count)||
       !ammo_reader_offset(api,"ui/ammo.catalog_bits",next.bits)||
       !ammo_reader_offset(api,"ui/ammo.catalog_keys",next.keys)||
       !ammo_reader_offset(api,"ui/ammo.catalog_values",next.values)||
       !ammo_reader_offset(api,"ui/ammo.catalog_category",next.category)||
       !ammo_reader_offset(api,"ui/ammo.catalog_subtype",next.subtype))return false;
    // ItemInfo/ItemCategory are not reflected in these type dumps. Capture the selector's own routing:
    // subtract base then delta to reach Ammo; subtract first then delta to reach arrow and spell.
    int64_t base=0,delta=0,first=0,step=0;
    if(!ammo_reader_offset(api,"ui/ammo.catalog_category_base",base)||
       !ammo_reader_offset(api,"ui/ammo.catalog_category_delta",delta)||
       !ammo_reader_offset(api,"ui/ammo.catalog_subtype_first",first)||
       !ammo_reader_offset(api,"ui/ammo.catalog_subtype_delta",step)||
       base>UINT8_MAX||delta>UINT8_MAX||first>UINT8_MAX||step>UINT8_MAX)return false;
    // 83 /5 sign-extends each captured immediate, even though sigdb's d8 is an unsigned byte.
    const int64_t ammo=int64_t(static_cast<int8_t>(base))+static_cast<int8_t>(delta);
    const int64_t arrow=static_cast<int8_t>(first),spell=arrow+static_cast<int8_t>(step);
    if(ammo<0||ammo>UINT8_MAX||arrow<0||spell<0||spell>UINT8_MAX||arrow==spell)return false;
    next.ammo=ammo;next.first=arrow;next.second=spell;
    out=next;return true;
}
inline bool ammo_held_info_offset(const KilnApi* api,int64_t& out) {
    return api&&api->feature&&api->feature({"ui.ammo.context",15})&&ammo_reader_offset(api,"ui/ammo.held_info",out);
}
} // namespace kiln::tools
