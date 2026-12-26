// SPDX-License-Identifier: MIT
// Kiln's model particle (since 33.x, api-appearance D): the child entry of a ParticleBlock with a Model. It simulates like Kiln's
// sprite (the same KS_* fields: life, speed, spread, shape, acceleration, drag, spin, roll, size, alpha, colour), then draws one game
// RenderModel per particle through the game's own model-particle path instead of a transparent quad:
//  - the model is the u32 handle the game writes at KMP_MODEL through a `models` patch point (VfxModelPatchPoint, docs/re/vfx.md 2.4);
//    KMP_NO_MODEL (the cook's value, kept when no patch point names a model) draws nothing;
//  - one keen::RenderInstanceData per particle in g_modelInstances, its slot from g_modelInstanceCounter, refused past
//    VfxUpdateBuffer.maxModelInstanceCount (the counter is given back, as for the transparent lists);
//  - the previous frame's transform for motion vectors through the game's GPU hash map, keyed (chunkId << 20 | instance << 12 |
//    particle << 4 | 1), probed and inserted exactly as the vanilla model modules do (docs/re/vfx.md 3.3.1). Culling and every raster
//    pass are the game's own, from the model's cooked bounds.
// Transform, in this order: the model turns about KMP_SPIN_AXIS (instance space) by the particle's roll (KS_ROLL at spawn, KS_SPIN per
// second); with KMP_FLAG_ORBIT it is then carried round its simulated position on a circle of KMP_ORBIT_RADIUS about KMP_ORBIT_AXIS,
// starting KMP_ORBIT_PHASE from the start direction (the instance's +x made perpendicular to the axis; +z when the axis is x). The orbit
// moves the model and never turns it. Angles follow the right-hand rule: a positive angle about +y turns +x towards -z.
#include "kiln_particle.hlsl"

[[vk::binding(24, 1)]] RWByteAddressBuffer g_modelInstances;                 // keen::RenderInstanceData, stride 128
[[vk::binding(25, 1)]] RWByteAddressBuffer g_prevModelInstances;             // the same; Kiln writes the previous transform (first 32 B)
[[vk::binding(26, 1)]] RWByteAddressBuffer g_modelInstanceCounter;           // u32
[[vk::binding(37, 1)]] ByteAddressBuffer   g_previousModelTransformSource;   // PackedShaderWorldTransform, stride 32
[[vk::binding(43, 1)]] ByteAddressBuffer   g_gpuHashMapSource;               // {u32 key, u32 value}
[[vk::binding(44, 1)]] RWByteAddressBuffer g_gpuHashMapTarget;
[[vk::binding(45, 1)]] RWByteAddressBuffer g_previousModelTransformTarget;

#define KU_MAX_MODEL_INSTANCES 0x4b4   // byte offset of VfxUpdateBuffer.maxModelInstanceCount (1204): the cap is read, not a constant
#define KC_CHUNK_ID            64      // VfxChunkUpdateBuffer.chunkId

float4 kQuatAxisAngle(float3 axis, float angle)
{
    float s = sin(angle * 0.5f);
    return float4(axis * s, cos(angle * 0.5f));
}

// A unit axis from the block, +y when it is not one (the builder refuses those; this keeps a bad block harmless).
float3 kUnitAxis(uint off)
{
    float3 a = kParamF3(off);
    float n = dot(a, a);
    return (kFinite(a) && n > 1.0e-12f) ? a / sqrt(n) : float3(0.0f, 1.0f, 0.0f);
}

// The orbit's start direction in the instance's space: +x made perpendicular to the axis, +z when the axis is (nearly) x.
float3 kOrbitStart(float3 axis)
{
    float3 x = float3(1.0f, 0.0f, 0.0f) - axis * axis.x;
    if (dot(x, x) < 1.0e-6f)
        x = float3(0.0f, 0.0f, 1.0f) - axis * axis.z;
    return normalize(x);
}

// An angle in [0, 2 pi): floor, not fmod (one wrap rule on every compiler; spvsim runs it as the GPU does).
float kWrapTau(float a) { return a - 6.28318548f * floor(a * 0.159154937f); }

uint kPackUnorm8(float x) { return (uint)(saturate(x) * 255.0f + 0.5f); }
float kLinearToSrgb(float c) { return c <= 0.0031308f ? c * 12.92f : 1.055f * pow(c, 1.0f / 2.4f) - 0.055f; }

// The hash map slot a key starts its probe at (the vanilla modules' finalizer).
uint kHashSlot(uint key)
{
    uint h = (key ^ (key >> 16)) * 0x85ebca6bu;
    h = (h ^ (h >> 13)) * 0xc2b2ae35u;
    return (h ^ (h >> 16)) & KR_HASH_MASK;
}

// A PackedShaderWorldTransform (32 B). A macro: glslang's HLSL does not pass buffers to functions everywhere.
#define K_STORE_TRANSFORM(b, off, pos, scale, q) { b.Store3((off), (pos)); b.Store((off) + 12, asuint(scale)); b.Store4((off) + 16, asuint(q)); }

void kAppendModel(KilnParticle p, uint model, float3 world, float scale, float4 orientation, float3 color, float alpha)
{
    uint n;
    g_modelInstanceCounter.InterlockedAdd(0, 1u, n);
    if (n >= kUpdateU(KU_MAX_MODEL_INSTANCES)) {
        uint undo;
        g_modelInstanceCounter.InterlockedAdd(0, KILN_MINUS_ONE, undo);
        return;
    }
    uint3 pos = asuint(int3(round(world * 131072.0f)));
    uint key = (g_chunkUpdate.Load(p.chunk + KC_CHUNK_ID) << 20) | (p.instance << 12) | (p.id << 4) | 1u;

    // the previous frame's transform of this particle, else this frame's (no motion)
    uint3 prevPos = pos;
    float prevScale = scale;
    float4 prevQ = orientation;
    uint slot = kHashSlot(key);
    for (uint i = 0; i < KR_HASH_PROBES; i++) {
        uint k = g_gpuHashMapSource.Load(slot * 8);
        if (k == key) {
            uint at = g_gpuHashMapSource.Load(slot * 8 + 4) * KR_TRANSFORM_SIZE;
            prevPos = g_previousModelTransformSource.Load3(at);
            prevScale = asfloat(g_previousModelTransformSource.Load(at + 12));
            prevQ = asfloat(g_previousModelTransformSource.Load4(at + 16));
            break;
        }
        if (k == KILN_MINUS_ONE)
            break;
        slot = (slot + 1u) & KR_HASH_MASK;
    }

    uint off = n * KR_STRIDE;
    K_STORE_TRANSFORM(g_modelInstances, off, pos, scale, orientation);
    float3 c = float3(kLinearToSrgb(saturate(color.x)), kLinearToSrgb(saturate(color.y)), kLinearToSrgb(saturate(color.z)));
    g_modelInstances.Store(off + KR_TINT, kPackUnorm8(c.x) | kPackUnorm8(c.y) << 8 | kPackUnorm8(c.z) << 16 | 255u << 24);
    g_modelInstances.Store(off + KR_GRADIENT_MAP, 0u);
    g_modelInstances.Store(off + KR_HIGHLIGHT, 0u);
    g_modelInstances.Store(off + KR_FLAGS_EMISSIVE, KR_FLAGS_EMISSIVE_VANILLA);
    float4 dissolve = float4(kParamF3(p.params + KMP_DISSOLVE), kParamF(p.params + KMP_DISSOLVE + 12));
    g_modelInstances.Store4(off + KR_DISSOLVE, asuint(float4(dissolve.xyz, 1.0f / max(dissolve.w, 0.001f))));
    g_modelInstances.Store(off + KR_EDGE, asuint(kParamF(p.params + KMP_EDGE)));
    g_modelInstances.Store(off + KR_ALPHA_CLIP, kPackUnorm8(alpha) & 255u);
    for (uint w = 72; w < KR_MODEL; w += 4)
        g_modelInstances.Store(off + w, 0u);   // blend shapes, cloth, default tints, skin, decal and wetness offsets: none
    g_modelInstances.Store(off + KR_MODEL, model);
    g_modelInstances.Store(off + KR_GROUP, KILN_MINUS_ONE);
    K_STORE_TRANSFORM(g_prevModelInstances, off, prevPos, prevScale, prevQ);

    // this frame's transform for the next frame, under the same key
    slot = kHashSlot(key);
    for (uint j = 0; j < KR_HASH_PROBES; j++) {
        uint old;
        g_gpuHashMapTarget.InterlockedCompareExchange(slot * 8, KILN_MINUS_ONE, key, old);
        if (old == KILN_MINUS_ONE || old == key) {
            g_gpuHashMapTarget.Store(slot * 8 + 4, n);
            K_STORE_TRANSFORM(g_previousModelTransformTarget, n * KR_TRANSFORM_SIZE, pos, scale, orientation);
            break;
        }
        slot = (slot + 1u) & KR_HASH_MASK;
    }
}

[numthreads(32, 1, 1)]
void cs_main(uint3 id : SV_DispatchThreadID)
{
    KilnParticle p;
    if (!kBegin(id.x, KMP_STATE_SIZE, p))
        return;

    float dt = kUpdateF(KU_TIME_STEP);
    float3 origin = kInstF3(p.instance, KI_POSITION);
    float4 rotation = kInstF4(p.instance, KI_ORIENTATION);
    float instScale = kInstF(p.instance, KI_SCALE);
    KilnPlay play = kPlay(p.instance);
    bool orbit = (kParamU(p.params + KMP_FLAGS) & KMP_FLAG_ORBIT) != 0;

    float age, life, roll, spin, orbitRate, orbitAngle;
    float3 position, velocity;
    if (p.tick == 0) {
        life = max(kRandomRange(p.rng, kParamF(p.params + KS_LIFE_MIN), kParamF(p.params + KS_LIFE_MAX)), 0.001f);
        float speed = kRandomRange(p.rng, kParamF(p.params + KS_SPEED_MIN), kParamF(p.params + KS_SPEED_MAX)) * play.speed;
        float3 outward;
        float3 offset = kSpawnOffset(p.params, p.rng, outward);
        uint  kind = kParamU(p.params + KS_SPREAD_KIND);
        float3 dir;
        if (kind == KS_SPREAD_OUTWARD) {
            dir = outward;
        } else {
            float cosMax = kind == KS_SPREAD_SPHERE ? -1.0f : (kind == KS_SPREAD_CONE ? cos(kParamF(p.params + KS_SPREAD_ANGLE)) : 1.0f);
            float cosT = kRandomRange(p.rng, cosMax, 1.0f);
            float sinT = sqrt(saturate(1.0f - cosT * cosT));
            float phi  = kRandomRange(p.rng, 0.0f, 6.28318548f);
            dir = float3(sinT * cos(phi), cosT, sinT * sin(phi));
        }
#ifdef KILN_LOCAL_SPACE
        // Keep the whole path in the attachment's unscaled axes, including acceleration and gravity below.
        position = offset;
        velocity = dir * speed;
#else
        position = origin + kQuatRotate(rotation, offset * instScale);
        velocity = kQuatRotate(rotation, dir) * speed * instScale;
#endif
        roll = kRandomRange(p.rng, kParamF(p.params + KS_ROLL_MIN), kParamF(p.params + KS_ROLL_MAX));
        spin = kRandomRange(p.rng, kParamF(p.params + KS_SPIN_MIN), kParamF(p.params + KS_SPIN_MAX));
        orbitRate = orbit ? kRandomRange(p.rng, kParamF(p.params + KMP_ORBIT_RATE_MIN), kParamF(p.params + KMP_ORBIT_RATE_MAX)) : 0.0f;
        orbitAngle = kParamF(p.params + KMP_ORBIT_PHASE);
        age = 0.0f;
    } else {
        age        = kStateF(p.state + KS_S_AGE);
        life       = kStateF(p.state + KS_S_LIFE);
        position   = kStateF3(p.state + KS_S_POS);
        velocity   = kStateF3(p.state + KS_S_VEL);
        roll       = kStateF(p.state + KS_S_ROLL);
        spin       = kStateF(p.state + KS_S_SPIN);
        orbitRate  = kStateF(p.state + KMP_S_ORBIT_RATE);
        orbitAngle = kStateF(p.state + KMP_S_ORBIT_ANGLE);
    }

    // A paused (draw-only) step draws the particle where it is and changes nothing.
    if (p.phase != KP_DRAW_ONLY) {
        age += dt;
        velocity += kParamF3(p.params + KS_ACCEL_X) * dt;
        velocity *= exp(-max(kParamF(p.params + KS_DRAG), 0.0f) * dt);
        position += velocity * dt;
        roll += spin * dt;
        orbitAngle += orbitRate * dt;
    }
    // Keep the angles small, so a long-lived particle does not lose precision.
    roll = kFinite1(roll) ? kWrapTau(roll) : 0.0f;
    orbitAngle = kFinite1(orbitAngle) ? kWrapTau(orbitAngle) : 0.0f;
    life = max(life, 0.001f);
    float t = saturate(age / life);

    bool alive = age < life && kFinite(position) && kFinite(velocity);
#ifndef KILN_LOCAL_SPACE
    alive = alive && all(abs(position) < (float)KILN_VFX_MAX_WORLD);
#endif

    uint instFlags = kInstU(p.instance, KI_FLAGS);
    uint model = kParamU(p.params + KMP_MODEL);
    if (alive && model != KMP_NO_MODEL && p.phase != KP_UPDATE_ONLY && (instFlags & KI_FLAG_HIDDEN) == 0) {
        float size = min(kCurve(p.params + KS_SIZE_CURVE, t) * instScale * play.size, (float)KILN_VFX_MAX_SCALE);
        float3 color = kCurve3(p.params + KS_COLOR_CURVE, t) * play.tint * play.brightness;
        float alpha = saturate(kCurve(p.params + KS_ALPHA_CURVE, t) * play.alpha);
        float4 orientation = kQuatMul(rotation, kQuatAxisAngle(kUnitAxis(p.params + KMP_SPIN_AXIS), roll));
        float3 world = position;
        if (orbit) {
            float3 axis = kUnitAxis(p.params + KMP_ORBIT_AXIS);
            float3 arm = kQuatRotate(kQuatAxisAngle(axis, orbitAngle), kOrbitStart(axis)) * kParamF(p.params + KMP_ORBIT_RADIUS);
#ifdef KILN_LOCAL_SPACE
            world += arm;
#else
            world += kQuatRotate(rotation, arm) * instScale;
#endif
        }
#ifdef KILN_LOCAL_SPACE
        // Only this draw can be out of the world. The slot can come back, even on a draw-only step.
        world = origin + kQuatRotate(rotation, world * instScale);
#endif
        if (size > 0.0f && alpha > 0.0f && kFinite(world) && all(abs(world) < (float)KILN_VFX_MAX_WORLD) && kFinite(orientation.xyz) &&
            kFinite1(orientation.w) && kFinite(color))
            kAppendModel(p, model, world, size, orientation, color, alpha);
    }

    if (p.phase != KP_DRAW_ONLY && alive) {
        kStorePutF(p.state + KS_S_AGE, age);
        kStorePutF(p.state + KS_S_LIFE, life);
        kStorePutF3(p.state + KS_S_POS, position);
        kStorePutF3(p.state + KS_S_VEL, velocity);
        kStorePutF(p.state + KS_S_ROLL, roll);
        kStorePutF(p.state + KS_S_SPIN, spin);
        kStorePutF(p.state + KS_S_AUX, 0.0f);
        kStorePutF(p.state + KMP_S_ORBIT_RATE, orbitRate);
        kStorePutF(p.state + KMP_S_ORBIT_ANGLE, orbitAngle);
    }
    kEnd(p, alive, false);
}
