// SPDX-License-Identifier: MIT
// The particle kit, part 2: Kiln's sprite module, calling the hooks (kiln_sprite_hooked.hlsl: link points for a mod's hook module). The child entry of
// a ParticleBlock: simulates, then appends one TransparentInstanceData that the game's Transparent_Forward* shaders draw.
#include "kiln_particle.hlsl"

// The rotation that takes a mesh's own x, y and z onto these: unit, at right angles, x = cross(y, z).
float4 kQuatFromAxes(float3 x, float3 y, float3 z)
{
    float trace = x.x + y.y + z.z;
    if (trace > 0.0f) {
        float s = sqrt(trace + 1.0f) * 2.0f;
        return float4((y.z - z.y) / s, (z.x - x.z) / s, (x.y - y.x) / s, 0.25f * s);
    }
    if (x.x > y.y && x.x > z.z) {
        float s = sqrt(1.0f + x.x - y.y - z.z) * 2.0f;
        return float4(0.25f * s, (y.x + x.y) / s, (z.x + x.z) / s, (y.z - z.y) / s);
    }
    if (y.y > z.z) {
        float s = sqrt(1.0f + y.y - x.x - z.z) * 2.0f;
        return float4((y.x + x.y) / s, 0.25f * s, (z.y + y.z) / s, (z.x - x.z) / s);
    }
    float s = sqrt(1.0f + z.z - x.x - y.y) * 2.0f;
    return float4((z.x + x.z) / s, (z.y + y.z) / s, 0.25f * s, (x.y - y.x) / s);
}

// KS_FLAG_ALIGN_GROUND and KS_FLAG_ALIGN_ACROSS: a quad across `normal` (unit), its picture's top towards `top`. Its front (-z) is
// turned to the side the camera is on, so it shows from both sides. Roll turns it about `normal` itself (right-hand rule).
float4 kAlignedRotation(float3 normal, float3 top, float3 toCamera, float roll)
{
    float3 ahead = dot(normal, toCamera) >= 0.0f ? -normal : normal;   // the mesh's +z: away from the viewer
    float3 up = top - ahead * dot(top, ahead);
    if (dot(up, up) < 1.0e-6f) {   // the top points straight through the quad: any direction in it
        float3 other = abs(ahead.x) < 0.9f ? float3(1.0f, 0.0f, 0.0f) : float3(0.0f, 0.0f, 1.0f);
        up = other - ahead * dot(other, ahead);
    }
    up = normalize(up);
    return kQuatMul(float4(normal * sin(roll * 0.5f), cos(roll * 0.5f)), kQuatFromAxes(cross(up, ahead), up, ahead));
}

[numthreads(32, 1, 1)]
void cs_main(uint3 id : SV_DispatchThreadID)
{
    KilnParticle p;
    if (!kBegin(id.x, KS_STATE_SIZE, p))
        return;

    KilnSprite s;
    KilnContext c;
    c.dt       = kUpdateF(KU_TIME_STEP);
    c.time     = kUpdateU(KU_TIME);
    c.origin   = kInstF3(p.instance, KI_POSITION);
    c.rotation = kInstF4(p.instance, KI_ORIENTATION);
    c.scale    = kInstF(p.instance, KI_SCALE);
    c.wind     = kUpdateF3(KU_WIND_DIRECTION);
    c.sun      = kUpdateF3(KU_SUN_DIRECTION);
    c.play     = kPlay(p.instance);
    c.params   = p.params;
    c.user0    = float4(kParamF(p.params + KS_USER), kParamF(p.params + KS_USER + 4), kParamF(p.params + KS_USER + 8), kParamF(p.params + KS_USER + 12));
    c.user1    = float4(kParamF(p.params + KS_USER + 16), kParamF(p.params + KS_USER + 20), kParamF(p.params + KS_USER + 24), kParamF(p.params + KS_USER + 28));
    c.index    = p.id;
    float4 view = kUpdateF4(KU_CAMERA_ORIENTATION);   // a camera looks along its own +z, +y up (left-handed)
    c.cameraPosition = kUpdateF3(KU_CAMERA_POSITION);
    c.cameraForward  = kQuatRotate(view, float3(0.0f, 0.0f, 1.0f));
    c.cameraUp       = kQuatRotate(view, float3(0.0f, 1.0f, 0.0f));
    c.numbers0 = kNumbers(p.instance, 0);
    c.numbers1 = kNumbers(p.instance, 4);
    s.alive    = true;

    if (p.tick == 0) {
        s.life = max(kRandomRange(p.rng, kParamF(p.params + KS_LIFE_MIN), kParamF(p.params + KS_LIFE_MAX)), 0.001f);
        float speed = kRandomRange(p.rng, kParamF(p.params + KS_SPEED_MIN), kParamF(p.params + KS_SPEED_MAX)) * c.play.speed;
        // A start point on the spawn shape, and the way out of it.
        float3 outward;
        float3 offset = kSpawnOffset(p.params, p.rng, outward);
        // A direction: y up, then spread.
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
        s.position = offset;
        s.velocity = dir * speed;
#else
        s.position = c.origin + kQuatRotate(c.rotation, offset * c.scale);
        s.velocity = kQuatRotate(c.rotation, dir) * speed * c.scale;
#endif
        s.roll = kRandomRange(p.rng, kParamF(p.params + KS_ROLL_MIN), kParamF(p.params + KS_ROLL_MAX));
        s.spin = kRandomRange(p.rng, kParamF(p.params + KS_SPIN_MIN), kParamF(p.params + KS_SPIN_MAX));
        s.age  = 0.0f;
        s.aux  = 0.0f;
#ifdef KILN_SPAWN
        s.rng = p.rng;
        c.t = 0.0f;
        KILN_SPAWN(s, c);
        kSanitizeSprite(s);
        p.rng = s.rng;
#endif
    } else {
        s.age      = kStateF(p.state + KS_S_AGE);
        s.life     = kStateF(p.state + KS_S_LIFE);
        s.position = kStateF3(p.state + KS_S_POS);
        s.velocity = kStateF3(p.state + KS_S_VEL);
        s.roll     = kStateF(p.state + KS_S_ROLL);
        s.spin     = kStateF(p.state + KS_S_SPIN);
        s.aux      = kStateF(p.state + KS_S_AUX);
    }

#ifdef KILN_LOCAL_SPACE
    if (p.phase == KP_DRAW_ONLY) c.dt = 0.0f;
#endif
    s.age += c.dt;
    s.velocity += kParamF3(p.params + KS_ACCEL_X) * c.dt;
    s.velocity *= exp(-max(kParamF(p.params + KS_DRAG), 0.0f) * c.dt);
    s.position += s.velocity * c.dt;
    s.roll += s.spin * c.dt;
    s.life = max(s.life, 0.001f);
    c.t = saturate(s.age / s.life);
#ifdef KILN_UPDATE
    s.rng = p.rng;
    KILN_UPDATE(s, c);
    kSanitizeSprite(s);
    p.rng = s.rng;
    s.life = max(s.life, 0.001f);
    c.t = saturate(s.age / s.life);
#endif

    // Particles outlive a stopped instance, so an effect's end looks natural. The game frees all of them at the kill time.
    bool alive = s.alive && s.age < s.life && kFinite(s.position) && kFinite(s.velocity);
#ifndef KILN_LOCAL_SPACE
    alive = alive && all(abs(s.position) < (float)KILN_VFX_MAX_WORLD);
#endif

    uint instFlags = kInstU(p.instance, KI_FLAGS);
    if (alive && p.phase != KP_UPDATE_ONLY && (instFlags & KI_FLAG_HIDDEN) == 0) {
        float3 world = s.position;
        float3 motion = s.velocity;
#ifdef KILN_LOCAL_SPACE
        // Only the draw uses the current slot transform. Leave the state in local metres for the next tick.
        world = c.origin + kQuatRotate(c.rotation, s.position * c.scale);
        motion = kQuatRotate(c.rotation, s.velocity * c.scale);
#endif
        uint mesh = kParamU(p.params + KS_MESH);
        float t = c.t;
        float size = kCurve(p.params + KS_SIZE_CURVE, t) * c.scale * c.play.size;
        KilnLook look;
        look.scale   = float3(size, size, size);
        look.color   = kCurve3(p.params + KS_COLOR_CURVE, t) * c.play.tint * c.play.brightness;
        look.alpha   = kCurve(p.params + KS_ALPHA_CURVE, t) * c.play.alpha;
        look.roll    = s.roll;
        look.visible = true;
        uint  spriteFlags = kParamU(p.params + KS_FLAGS);
        bool  faceCamera = (spriteFlags & KS_FLAG_FACE_CAMERA) != 0;
        if (faceCamera && (spriteFlags & KS_FLAG_ALIGN_VELOCITY) != 0) {
            // The velocity in the camera's own axes; the quad's +y turns onto its projection, and grows with the speed.
            float4 camera = kUpdateF4(KU_CAMERA_ORIENTATION);
            float3 v = kQuatRotate(float4(-camera.xyz, camera.w), motion);
            if (v.x * v.x + v.y * v.y > 1.0e-8f)
                look.roll = atan2(-v.x, v.y);
            look.scale.y = size + max(kParamF(p.params + KS_STRETCH), 0.0f) * length(motion);
        }
#ifdef KILN_DRAW
        KILN_DRAW(look, s, c);
        kSanitizeLook(look);
#endif
        float3 scale = clamp(look.scale, float3(0.0f, 0.0f, 0.0f), float3(KILN_VFX_MAX_SCALE, KILN_VFX_MAX_SCALE, KILN_VFX_MAX_SCALE));
        float alpha = saturate(look.alpha);
        float3 color = look.color;
#ifdef KILN_LOCAL_SPACE
        look.visible = kFinite(world) && kFinite(motion) && all(abs(world) < (float)KILN_VFX_MAX_WORLD);
#endif
        if (look.visible && mesh != 0 && max(scale.x, max(scale.y, scale.z)) > 0.0f && alpha > 0.0f && kFinite(color) && kFinite(scale) &&
            kFinite1(look.roll) && g_vfxMeshes.Load(mesh * 32 + 12) != 0) {
            // VfxMeshLayout.boundingSphere sizes the cull. Its centre counts as extra radius: conservative, never culls too much.
            float3 sphereCenter = float3(asfloat(g_vfxMeshes.Load(mesh * 32 + 16)), asfloat(g_vfxMeshes.Load(mesh * 32 + 20)), asfloat(g_vfxMeshes.Load(mesh * 32 + 24)));
            float cullRadius = (length(sphereCenter) + asfloat(g_vfxMeshes.Load(mesh * 32 + 28))) * max(scale.x, max(scale.y, scale.z));
            if (!kCulled(world, cullRadius)) {
                float4 base = faceCamera ? kUpdateF4(KU_CAMERA_ORIENTATION) : c.rotation;
                float4 turn = kQuatRollZ(look.roll);
                // KS_FLAG_SPIN_AXIS (since 33.28): a quad that doesn't face the camera turns about the axis its block names
                // ("spinAxis"; a circle on the ground: the effect's up). Without it, about the quad's own z as before.
                if (!faceCamera && (spriteFlags & KS_FLAG_SPIN_AXIS) != 0)
                    turn = float4(kParamF3(p.params + KS_SPIN_AXIS) * sin(look.roll * 0.5f), cos(look.roll * 0.5f));
                float4 rotation = kQuatMul(base, turn);
                // "align": "ground" and "across" (since 33.28): neither to the camera nor with the quad's own plane.
                uint aligned = spriteFlags & (KS_FLAG_ALIGN_GROUND | KS_FLAG_ALIGN_ACROSS);
                if (!faceCamera && aligned != 0) {
                    float3 normal = float3(0.0f, 1.0f, 0.0f);                          // the ground's
                    float3 top = kQuatRotate(c.rotation, float3(0.0f, 0.0f, 1.0f));    // the picture points where the effect does
                    if (aligned == KS_FLAG_ALIGN_ACROSS) {
                        normal = motion;
                        // not a ?: — that reads both sides, and a block without the flag ends before KS_SPIN_AXIS
                        if ((spriteFlags & KS_FLAG_SPIN_AXIS) != 0) normal = kQuatRotate(c.rotation, kParamF3(p.params + KS_SPIN_AXIS));
                        if (dot(normal, normal) < 1.0e-30f) normal = top;              // no speed: across the effect's forward (one that drag slows keeps its way)
                        normal = normalize(normal);
                        top = float3(0.0f, 1.0f, 0.0f);
                    }
                    rotation = kAlignedRotation(normal, top, kUpdateF3(KU_CAMERA_POSITION) - world, look.roll);
                }
                float emissive = saturate(kParamF(p.params + KS_EMISSIVE));
                color *= lerp(1.0f, kUpdateF(KU_EXPOSURE_CORRECTION), emissive);
                float fps = kParamF(p.params + KS_FLIPBOOK_FPS);
                uint flip = kParamU(p.params + KS_FLIPBOOK);
                float frames = max((float)((flip & 0xffffu) * (flip >> 16)), 1.0f);
                float flipTime = fps > 0.0f ? s.age * fps / frames : t * 0.999f;
                // Finite hook outputs can still overflow in these later calculations (notably age * fps). Check the final record.
                if (kFinite(rotation.xyz) && kFinite1(rotation.w) && kFinite(color) && kFinite1(flipTime))
                    kAppendDraw(p, kParamU(p.params + KS_DRAW_FLAGS), mesh, world, rotation, scale, color, alpha, flipTime);
            }
        }
    }

    if (p.phase != KP_DRAW_ONLY && alive) {
        kStorePutF(p.state + KS_S_AGE, s.age);
        kStorePutF(p.state + KS_S_LIFE, s.life);
        kStorePutF3(p.state + KS_S_POS, s.position);
        kStorePutF3(p.state + KS_S_VEL, s.velocity);
        kStorePutF(p.state + KS_S_ROLL, s.roll);
        kStorePutF(p.state + KS_S_SPIN, s.spin);
        kStorePutF(p.state + KS_S_AUX, s.aux);
    }
    kEnd(p, alive, false);
}
