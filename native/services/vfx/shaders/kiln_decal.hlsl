// SPDX-License-Identifier: MIT
// Kiln's ground decal: a root entry with no child. One record in the game's decal list while it lives, as kiln_light puts one light in
// the point light list. The game sorts the list (ascending, a higher key paints on top), culls it into clusters and blends it into the
// surface in its lighting pass, so a decal gets the scene's normal light and shadow. Parameters: kiln_vfx_params.h, KD_*.
// Built a second time with KILN_DECAL_GRASS (kiln_decal_grass.spv, for a decal with flattenGrass above 0): the same record, and one more in
// the list the game's grass scattering reads, as the game's boss decals write it. That pass shrinks every grass instance inside the box by
// mix(1, the material's scatter map, color.a); the map is 0 where the image is painted (cook/material.cpp).
#include "kiln_vfx.hlsl"

// One step of a small integer mix, so the yaw depends on every word of the place and of the block.
uint kDecalMix(uint h, uint w)
{
    h = (h ^ w) * 0x9e3779b1u;
    return h ^ (h >> 15);
}

// The angle about the surface normal. It comes from the place and the block, not from the particle's random seed, so every player
// draws the same one.
float kDecalYaw(KilnParticle p)
{
    uint h = kParamU(p.params + KD_SEED);
    for (uint k = 0; k < 3; k++)
        h = kDecalMix(h, kInstU(p.instance, KI_POSITION + 4 * k));
    h = kDecalMix(h, h >> 7);
    float t = float(h >> 8) * (1.0f / 16777216.0f);
    float low = kParamF(p.params + KD_YAW_MIN);
    return low + (kParamF(p.params + KD_YAW_MAX) - low) * t;
}

// GraphicsMatrix43 row: the box coordinate of a camera-relative position along one axis.
void kStoreRow(uint base, float3 axis, float half, float3 centre)
{
    float3 row = axis / half;
    float4 full = float4(row, dot(row, -centre));
    g_decalList.Store4(base, asuint(full));
}

#ifdef KILN_DECAL_GRASS
void kStoreGrassRow(uint base, float3 axis, float half, float3 centre)
{
    float3 row = axis / half;
    float4 full = float4(row, dot(row, -centre));
    g_grassDecalList.Store4(base, asuint(full));
}
#endif

[numthreads(32, 1, 1)]
void cs_main(uint3 id : SV_DispatchThreadID)
{
    KilnParticle p;
    if (!kBegin(id.x, KD_STATE_SIZE, p))
        return;

    bool  first = p.tick == 0;
    float dt    = kUpdateF(KU_TIME_STEP);
    float age   = first ? kPlayAge(p.instance) : kStateF(p.state + KD_S_AGE);
    float stopAge = first ? -1.0f : kStateF(p.state + KD_S_STOP_AGE);
    float yaw   = first ? kDecalYaw(p) : kStateF(p.state + KD_S_YAW);
    age += dt;

    uint  instFlags = kInstU(p.instance, KI_FLAGS);
    float lifetime = kParamF(p.params + KD_LIFETIME);
    float fadeIn   = kParamF(p.params + KD_FADE_IN);
    float fadeOut  = kParamF(p.params + KD_FADE_OUT);
    if ((instFlags & KI_FLAG_ACTIVE) == 0 && stopAge < 0.0f)
        stopAge = age;

    float fade = fadeIn > 0.0f ? saturate(age / fadeIn) : 1.0f;
    bool alive = true;
    if (lifetime > 0.0f) {
        if (fadeOut > 0.0f)
            fade *= saturate((lifetime - age) / fadeOut);
        alive = age < lifetime;
    }
    if (stopAge >= 0.0f) {
        if (fadeOut > 0.0f)
            fade *= saturate(1.0f - (age - stopAge) / fadeOut);
        alive = alive && fadeOut > 0.0f && age - stopAge < fadeOut;
    }

    uint material = kParamU(p.params + KD_MATERIAL);
    if (alive && material != 0 && p.phase != KP_UPDATE_ONLY && (instFlags & KI_FLAG_HIDDEN) == 0) {
        float instScale = kInstF(p.instance, KI_SCALE);
        float4 instRotation = kInstF4(p.instance, KI_ORIENTATION);
        KilnPlay play = kPlay(p.instance);
        // A half size past the world's range changes nothing on screen, and squaring it for the sphere would overflow. A bad value
        // is looked for before min() could turn it into a number.
        float3 half = kParamF3(p.params + KD_HALF) * (instScale * play.size);
        half = kFinite(half) ? min(half, (float)KILN_VFX_MAX_WORLD) : float3(0.0f, 0.0f, 0.0f);
        float3 centre = kInstF3(p.instance, KI_POSITION) + kQuatRotate(instRotation, kParamF3(p.params + KD_OFFSET) * instScale);
        float radius = length(half);
        float alpha = kParamF(p.params + KD_COLOR + 12) * play.alpha * fade;
        // Premultiplied, as the decal's texture is: the colour falls with the alpha. Black is a colour (a scorch mark), so a bad
        // value is looked for before max() could turn it into 0.
        float3 color = kParamF3(p.params + KD_COLOR) * play.tint * (play.brightness * alpha);
        // A centre outside the world's range would overflow the fixed point of kCameraRelative.
        if (alpha > 0.0f && all(half > 1.0e-6f) && kFinite(centre) && all(abs(centre) < (float)KILN_VFX_MAX_WORLD) &&
            kFinite(float3(radius, alpha, yaw)) && kFinite(color) && !kCulled(centre, radius)) {
            color = max(color, float3(0.0f, 0.0f, 0.0f));
            uint counterOff = kUpdateU(KU_DECAL_COUNT);
            uint n = kCounterAdd(counterOff, 1u);
            if (n >= kUpdateU(KU_DECAL_CAP)) {
                kCounterAdd(counterOff, KILN_MINUS_ONE);
            } else {
                float s = sin(yaw), c = cos(yaw);
                float3 right = kQuatRotate(instRotation, float3(c, 0.0f, -s));    // the image's right: +x turned by the yaw
                float3 top = kQuatRotate(instRotation, float3(s, 0.0f, c));       // its top: +z turned by the yaw
                float3 down = kQuatRotate(instRotation, float3(0.0f, -1.0f, 0.0f));   // the painted side is -row2: up
                float3 relative = kCameraRelative(centre);
                uint base = n * KD_RECORD_STRIDE;
                kStoreRow(base + 0x00, right, half.x, relative);
                kStoreRow(base + 0x10, top, half.y, relative);
                kStoreRow(base + 0x20, down, half.z, relative);
                g_decalList.Store4(base + 0x30, asuint(float4(centre, radius)));
                g_decalList.Store4(base + 0x40, asuint(float4(color, alpha)));
                g_decalList.Store4(base + 0x50, uint4(0u, 0u, 0u, 0u));          // emissive tint and alpha: none
                g_decalList.Store(base + 0x60, material);
                g_decalList.Store(base + 0x64, kParamU(p.params + KD_NORMAL_FADE));
                g_decalList.Store(base + 0x68, 0u);                              // layerMask: no shader reads it, the game writes 0
                g_decalList.Store(base + 0x6c, 0u);                              // enableTransparencyCompositionMask: the same
                // Ascending sort, the higher key on top: the newest decal paints over older ones, and over the game's own, whose key
                // is its age in ticks. Kiln's age is the decal's own age, "age" at its start included, in 60ths of a second, so a player
                // who came later sees the same one on top. The instance and the particle break a tie of one moment.
                uint ticks = (uint)max(age * 60.0f - 0.5f, 0.0f);
                uint key = ((0x3ffffu - min(ticks, 0x3ffffu)) << 14) | (p.instance & 127u) << 7 | (p.id & 127u);
                g_decalSortData.Store(n * 8, key);
                g_decalSortData.Store(n * 8 + 4, n);
            }
        }
#ifdef KILN_DECAL_GRASS
        // The grass record: the same box and material. Its alpha is how hard the grass goes down now, so it follows the fades and the
        // play's alpha but not the image's own, and a decal that paints nothing can still clear grass. The sphere is the one the game's
        // modules write, wider than the box: grass planted just outside the view looks up the nearest cell inside it, and is still seen
        // when it leans in. Keyed by the distance to the camera (the factors of overlapping decals multiply: no order to keep).
        float flatten = kParamF(p.params + KD_FLATTEN);
        float weight = saturate(saturate(flatten) * play.alpha * fade);
        float grassRadius = 2.0f * radius + kUpdateF(KU_GRASS_DECAL_SIZE_OFFSET);
        if (kFinite(float3(flatten, grassRadius, yaw)) && weight > 0.0f && all(half > 1.0e-6f) && kFinite(centre) &&
            all(abs(centre) < (float)KILN_VFX_MAX_WORLD) && !kCulled(centre, grassRadius)) {
            uint counterOff = kUpdateU(KU_GRASS_DECAL_COUNT);
            uint n = kCounterAdd(counterOff, 1u);
            if (n >= kUpdateU(KU_GRASS_DECAL_CAP)) {
                kCounterAdd(counterOff, KILN_MINUS_ONE);
            } else {
                float s = sin(yaw), c = cos(yaw);
                float3 relative = kCameraRelative(centre);
                uint base = n * KD_RECORD_STRIDE;
                kStoreGrassRow(base + 0x00, kQuatRotate(instRotation, float3(c, 0.0f, -s)), half.x, relative);
                kStoreGrassRow(base + 0x10, kQuatRotate(instRotation, float3(s, 0.0f, c)), half.y, relative);
                kStoreGrassRow(base + 0x20, kQuatRotate(instRotation, float3(0.0f, -1.0f, 0.0f)), half.z, relative);
                g_grassDecalList.Store4(base + 0x30, asuint(float4(centre, grassRadius)));
                g_grassDecalList.Store4(base + 0x40, asuint(float4(0.0f, 0.0f, 0.0f, weight)));
                g_grassDecalList.Store4(base + 0x50, uint4(0u, 0u, 0u, 0u));
                g_grassDecalList.Store(base + 0x60, material);
                g_grassDecalList.Store(base + 0x64, kParamU(p.params + KD_NORMAL_FADE));
                g_grassDecalList.Store(base + 0x68, 0u);
                g_grassDecalList.Store(base + 0x6c, 0u);
                g_grassDecalSortData.Store(n * 8, asuint(length(relative)));
                g_grassDecalSortData.Store(n * 8 + 4, n);
            }
        }
#endif
    }

    if (p.phase != KP_DRAW_ONLY && alive) {
        kStorePutF(p.state + KD_S_AGE, age);
        kStorePutF(p.state + KD_S_STOP_AGE, stopAge);
        kStorePutF(p.state + KD_S_YAW, yaw);
    }
    kEnd(p, alive, true);
}
