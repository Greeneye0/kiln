// SPDX-License-Identifier: MIT
#include "services/kiln_ui_ammo.h"
#include <cstddef>
static_assert(sizeof(KilnUiAmmoRow)==16);
static_assert(sizeof(KilnUiAmmoPublish)==40);
static_assert(sizeof(KilnUiAmmoContext)==1064);
static_assert(sizeof(KilnUiAmmoPick)==32);
static_assert(sizeof(KilnUiAmmoApi)==40);
static_assert(offsetof(KilnUiAmmoApi,publish)==8);
static_assert(offsetof(KilnUiAmmoApi,context)==16);
static_assert(offsetof(KilnUiAmmoApi,take_picks)==24);
// v2 (since 0.2.0-dev.33.23): the lists the game's selection input reads.
static_assert(KILN_UI_AMMO_VERSION==2u);
static_assert(offsetof(KilnUiAmmoApi,list)==32);
static_assert(sizeof(KilnUiAmmoListRow)==16);
static_assert(offsetof(KilnUiAmmoListRow,count)==8);
static_assert(KUA_LIST_CAPACITY==128u&&KUA_LIST_HEAD_SIZE==64u);
static_assert(offsetof(KilnUiAmmoList,rows)==KUA_LIST_HEAD_SIZE);
static_assert(offsetof(KilnUiAmmoList,revision)==48&&offsetof(KilnUiAmmoList,step)==56);
static_assert(sizeof(KilnUiAmmoList)==64+128*16);
static_assert(KUA_STOCK_ARROW==0&&KUA_STOCK_SPELL==1&&KUA_STOCK_TERRAIN==2&&KUA_STOCK_BLUEPRINT==3&&KUA_STOCK_ROOF==4&&
              KUA_STOCK_OVERGROWTH==5&&KUA_STOCK_BAIT==6&&KUA_STOCK_COUNT==7&&KUA_STOCK_NONE==7&&KUA_STOCK_ACTIVE==0xffffffffu);
int main() {}
