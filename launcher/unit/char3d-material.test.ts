// The character material (src/editor/kiln/char3d/material.js): its patches find their anchors in THIS three.js's
// physical shader (a three.js update that moves one fails here), the defines follow the game's material flags, and the
// shared colour uniforms are shared. The pixels themselves are checked in a browser (tests/char3d.spec.ts).
import { expect, test } from "bun:test";
import * as THREE from "three";
// @ts-ignore: browser module
import * as Mat from "../src/editor/kiln/char3d/material.js";

const desc = (o: Record<string, unknown> = {}) => ({ name: "m", guid: "g", renderFlags: [], pbrFlags: [], tintBits: 0, constantReflectance: 0.5, multiplyAlbedoVertexColorChannelSwizzle: 255, texCoordScaling: [1, 1], anisotropyStrength: 0, maps: {}, ...o });
const tex = () => new THREE.Texture();

test("every patch finds its anchor in this three.js's physical shader", () => {
  const sh = { uniforms: {} as Record<string, unknown>, fragmentShader: THREE.ShaderLib.physical.fragmentShader, vertexShader: THREE.ShaderLib.physical.vertexShader };
  Mat.patchShader(sh, ["KILN_TINT", "KILN_PARAMS"], { kX: { value: 1 } });
  const fs = sh.fragmentShader;
  expect(fs.startsWith("#define KILN_TINT\n#define KILN_PARAMS\n")).toBe(true);
  for (const gone of ["#include <map_fragment>\n#include <color_fragment>", "#include <color_fragment>", "#include <alphatest_fragment>", "#include <roughnessmap_fragment>",
    "#include <metalnessmap_fragment>", "#include <normal_fragment_begin>", "#include <normal_fragment_maps>", "#include <lights_physical_fragment>"]) {
    expect(fs.includes(gone)).toBe(false);
  }
  // the tint, the gradient, the params channels, the alpha rules, the two-channel normal, the kept back normal, the debug out
  for (const want of ["kT += vec4( kTintColor0, 1.0 ) * texture2D( kTint0, vMapUv ).r", "clamp( 1.0 - kT.w, 0.0, 1.0 ) + kT.rgb",
    "texture2D( kGrad, vec2( clamp( diffuseColor.r, 0.0, 1.0 ), 0.5 ) ).rgb", "roughnessFactor *= kP.y", "metalnessFactor *= kP.x",
    "reflectedLight.indirectDiffuse *= kP.z", "diffuseColor.a = 2.0 * kA", "sqrt( clamp( 1.0 - dot( mapN.xy, mapN.xy ), 0.0, 1.0 ) )",
    "float faceDirection = 1.0;", "specularIntensityFactor *= 4.0 * kP.w * kP.w", "gl_FragColor = vec4( kDebugOut, diffuseColor.a )"]) {
    expect(fs).toContain(want);
  }
  expect(sh.uniforms.kX).toEqual({ value: 1 });
  expect(() => Mat.patch("abc", "zzz", "y")).toThrow(/three.js has no "zzz"/);
});

test("defines and passes follow the game's material flags", () => {
  const maps = { albedo: tex(), params: tex(), tint0: tex() };
  // the skin: tint + params + AO, opaque, front faces
  expect(Mat.definesOf(desc({ tintBits: 1, pbrFlags: ["SampleAo"] }), "opaque", maps).defines).toEqual(["KILN_PARAMS", "KILN_AO", "KILN_TINT"]);
  // hashed hair: two passes, the alpha test in the first and the blend in the second, two-sided keeping the front normal
  const hair = desc({ renderFlags: ["AlphaTested", "DoubleSided", "HashedAlpha"], pbrFlags: ["EnableHashedAlpha", "EnableGradientMap", "MultiplyAlphaByVertexAlpha"] });
  expect(Mat.passesOf(hair)).toEqual(["opaque", "blend"]);
  expect(Mat.definesOf(hair, "opaque", {}).defines).toEqual(["KILN_GRADIENT", "KILN_VERTEX_ALPHA", "KILN_ALPHA_TEST", "KILN_KEEP_BACK_NORMAL"]);
  expect(Mat.definesOf(hair, "blend", {}).defines).toEqual(["KILN_GRADIENT", "KILN_VERTEX_ALPHA", "KILN_HASH_BLEND", "KILN_KEEP_BACK_NORMAL"]);
  // eyelashes: alpha-tested only, flipped back normals (three's own two-sided behaviour)
  const lashes = desc({ renderFlags: ["AlphaTested", "DoubleSided"], pbrFlags: ["FlipBackfaceNormals"] });
  expect(Mat.passesOf(lashes)).toEqual(["opaque"]);
  expect(Mat.definesOf(lashes, "opaque", {}).defines).toEqual(["KILN_ALPHA_TEST"]);
  // reflectance from the params map when the constant is negative
  expect(Mat.definesOf(desc({ constantReflectance: -1 }), "opaque", { params: tex() }).defines).toContain("KILN_PARAM_REFLECTANCE");
});

test("a material: maps, UV scale, two-sided, anisotropy, reflectance, the cornea and the vertex colours", () => {
  const shared = Mat.sharedUniforms();
  const maps = { albedo: tex(), normal: tex(), params: tex(), tint2: tex() };
  const eyes = Mat.createMaterial(desc({ tintBits: 4, renderFlags: ["DoubleSided"], constantReflectance: 0.503 }), { maps, shared, look: { cornea: { strength: 0.8, roughness: 0.04 } } });
  expect(eyes.side).toBe(THREE.DoubleSide);
  expect(eyes.clearcoat).toBe(0.8);
  expect(eyes.clearcoatMap).toBe(maps.tint2);
  expect(eyes.specularIntensity).toBeCloseTo(4 * 0.503 * 0.503, 6);
  expect(eyes.vertexColors).toBe(false);  // swizzle 255: no vertex colour
  // the haircap: an 8x8 UV scale on every layer-0 sample (copies of the textures with their own repeat)
  const cap = Mat.createMaterial(desc({ texCoordScaling: [8, 8], anisotropyStrength: 0.5, pbrFlags: ["EnableAnisotropicSpecular", "EnableGradientMap"], multiplyAlbedoVertexColorChannelSwizzle: 0 }),
    { maps: { albedo: tex(), normal: tex(), params: tex() }, shared, slot: "hair" });
  expect(cap.map!.repeat.toArray()).toEqual([8, 8]);
  expect(cap.normalMap!.repeat.toArray()).toEqual([8, 8]);
  expect(cap.anisotropy).toBe(0.5);
  expect(cap.vertexColors).toBe(true);
  // a geometry without colours never multiplies by WebGL's default (black) colour
  const noColour = Mat.createMaterial(desc({ multiplyAlbedoVertexColorChannelSwizzle: 0 }), { maps: {}, shared, hasColor: false, white: tex() });
  expect(noColour.vertexColors).toBe(false);
  expect(noColour.userData.kiln.uniforms.kSwizzle.value).toBe(255);
  // the colours are shared: one value for every material, and the beard reads the beard's gradient
  const beard = Mat.createMaterial(desc({ pbrFlags: ["EnableGradientMap"] }), { maps: {}, shared, slot: "beard", white: tex() });
  expect(beard.userData.kiln.uniforms.kTintColor0).toBe(cap.userData.kiln.uniforms.kTintColor0);
  expect(beard.userData.kiln.uniforms.kGrad).toBe(shared.kGradBeard);
  expect(cap.userData.kiln.uniforms.kGrad).toBe(shared.kGradHair);
  // materials with the same defines share one program; a different pass does not
  const blend = Mat.createMaterial(desc({ renderFlags: ["AlphaTested", "HashedAlpha"] }), { maps: {}, shared, pass: "blend", white: tex() });
  expect(blend.transparent).toBe(true);
  expect(blend.depthWrite).toBe(false);
  expect(blend.customProgramCacheKey()).not.toBe(Mat.createMaterial(desc({ renderFlags: ["AlphaTested", "HashedAlpha"] }), { maps: {}, shared, white: tex() }).customProgramCacheKey());
  // freeing a material frees its UV-scaled copies too
  let freed = 0;
  cap.map!.addEventListener("dispose", () => freed++);
  Mat.disposeMaterial(cap);
  expect(freed).toBe(1);
});
