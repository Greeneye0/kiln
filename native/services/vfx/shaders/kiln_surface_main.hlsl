// SPDX-License-Identifier: MIT
// The surface kit for mods, part 2: the hook module's entry. It names the mod's KILN_SURFACE function kiln_surface_hook, the function
// Kiln's cook links into its own surface module. The entry itself is a stub: it never runs in the game (the cook drops it), it only
// keeps the compiler from dropping the hook. Build it with kiln-vfxcook surface build (glslangValidator -Od, which keeps functions apart).
// Guide: docs/kiln/modding/materials.md.
#include "kiln_surface.hlsl"

#ifndef KILN_SURFACE
#error define KILN_SURFACE as your function, float4 f(KilnSurface s), before including kiln_surface_main.hlsl
#endif
float4 kiln_surface_hook(KilnSurface s) { return KILN_SURFACE(s); }

[numthreads(32, 1, 1)]
void cs_main()
{
    KilnSurface s = (KilnSurface)0;
    float4 c = kiln_surface_hook(s);
}
