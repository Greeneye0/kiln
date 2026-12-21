// SPDX-License-Identifier: MIT
// kiln_markers.h's v1 layouts on a 64-bit host: the sizes (the header asserts them too, so this file also proves the
// header's asserts compile) and the offsets the managed mirror (Kiln.Markers/Native.cs) and future readers rely on.
#include <cstddef>
#include <cstdio>

#include "services/kiln_markers.h"

static_assert(sizeof(void*) == 8, "64-bit host");

#define SIZE(t, n) static_assert(sizeof(t) == (n), #t)
#define AT(t, f, n) static_assert(offsetof(t, f) == (n), #t "." #f)

SIZE(KilnMarkerSpec, 104);
SIZE(KilnMarkerResult, 280);
SIZE(KilnMarkerAnchorResult, 320);
SIZE(KilnMarkerIcon, 304);
SIZE(KilnMarkerChange, 192);
SIZE(KilnMarkerVisibility, 208);
SIZE(KilnMarkerCatalogChange, 280);
SIZE(KilnMarkersApi, 184);  // 160 before 1.0 (to send_ex)
SIZE(KilnMarkerSpecEx, 128);
AT(KilnMarkersApi, set_local_ex, 144);
AT(KilnMarkersApi, send_ex, 152);
// since 1.0: the reads, appended after send_ex; their record
AT(KilnMarkersApi, get_local, 160);
AT(KilnMarkersApi, list_client, 168);
AT(KilnMarkersApi, list_sent, 176);
SIZE(KilnMarkerRecord, 392);
AT(KilnMarkerRecord, source, 4);
AT(KilnMarkerRecord, flags, 12);
AT(KilnMarkerRecord, owner, 16);
AT(KilnMarkerRecord, publisher_generation, 24);
AT(KilnMarkerRecord, follow, 32);
AT(KilnMarkerRecord, follow_entity, 40);
AT(KilnMarkerRecord, surfaces, 44);
AT(KilnMarkerRecord, position, 48);
AT(KilnMarkerRecord, height, 72);
AT(KilnMarkerRecord, icon_type, 80);
AT(KilnMarkerRecord, priority, 88);
AT(KilnMarkerRecord, text_style, 96);
AT(KilnMarkerRecord, appearance, 104);
AT(KilnMarkerRecord, image, 112);
AT(KilnMarkerRecord, shape, 120);
AT(KilnMarkerRecord, ns, 128);
AT(KilnMarkerRecord, key, 193);
AT(KilnMarkerRecord, text, 258);
AT(KilnMarkerRecord, pad, 387);  // explicit: a later field goes at 392 or above
SIZE(KilnMarkerPeer, 48);
SIZE(KilnMarkerEnvelope, 40);
SIZE(KilnMarkersBridgeApi, 48);

AT(KilnMarkerSpec, key, 8);
AT(KilnMarkerSpec, position, 24);
AT(KilnMarkerSpec, follow, 48);
AT(KilnMarkerSpec, height, 56);
AT(KilnMarkerSpec, icon_type, 64);
AT(KilnMarkerSpec, priority, 72);
AT(KilnMarkerSpec, map_label_mode, 76);
AT(KilnMarkerSpec, text, 80);
AT(KilnMarkerSpec, text_style, 96);
AT(KilnMarkerSpec, show_icon, 100);
AT(KilnMarkerResult, affected, 20);
AT(KilnMarkerResult, reason, 24);
AT(KilnMarkerAnchorResult, anchor, 8);
AT(KilnMarkerAnchorResult, world_kind, 32);
AT(KilnMarkerAnchorResult, position, 40);
AT(KilnMarkerAnchorResult, reason, 64);
AT(KilnMarkerIcon, texture_guid, 16);
AT(KilnMarkerIcon, key, 32);
AT(KilnMarkerIcon, alias, 46);
AT(KilnMarkerIcon, texture_name, 175);
AT(KilnMarkerChange, world_epoch, 16);
AT(KilnMarkerChange, sequence, 40);
AT(KilnMarkerChange, affected, 48);
AT(KilnMarkerChange, owner, 56);
AT(KilnMarkerChange, key, 121);
AT(KilnMarkerVisibility, world_epoch, 16);
AT(KilnMarkerVisibility, requested, 48);
AT(KilnMarkerVisibility, reason, 60);
AT(KilnMarkerVisibility, owner, 72);
AT(KilnMarkerVisibility, key, 137);
AT(KilnMarkerCatalogChange, generation, 16);
AT(KilnMarkerCatalogChange, reason, 24);
AT(KilnMarkersApi, bind_owner, 8);
AT(KilnMarkersApi, set_local, 72);
AT(KilnMarkersApi, subscribe, 128);
AT(KilnMarkersApi, unsubscribe, 136);
AT(KilnMarkerPeer, generation, 32);
AT(KilnMarkerPeer, record_schema, 40);
AT(KilnMarkerEnvelope, bytes, 24);
AT(KilnMarkerEnvelope, length, 32);
AT(KilnMarkersBridgeApi, pump, 40);

int main() {
    std::puts("PASS kiln_markers.h: 13 struct and table sizes (v1 prefixes preserved), 65 field offsets (64-bit host)");
    return 0;
}
