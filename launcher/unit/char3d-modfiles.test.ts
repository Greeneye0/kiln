// The mod-model file rules of the character view (src/editor/kiln/char3d/modfiles.js): which paths a mod's glTF may name
// (inside its own folder of modded/looks/ only: no scheme, host, absolute path, backslash, control character or `..`
// above it), data: uris, the glTF's JSON, and how nodes and `attach` name the character's joints (as Kiln's model cook).
import { expect, test } from "bun:test";
// @ts-ignore: browser module
import * as MF from "../src/editor/kiln/char3d/modfiles.js";
import { glb, MOD_EVIL, MOD_HAT, MOD_SLEEVE, makeCubeman } from "./fixtures/char3d/cubeman";

test("modModelPath: a .glb or .gltf inside a mod's folder of modded/looks/, its segments decoded", () => {
  expect(MF.modModelPath("modded/looks/hats/hat.glb")).toEqual({ path: ["modded", "looks", "hats", "hat.glb"], root: ["modded", "looks", "hats"], dir: ["modded", "looks", "hats"] });
  expect(MF.modModelPath("modded/looks/My%20Mod/a/b.GLTF")).toEqual({ path: ["modded", "looks", "My Mod", "a", "b.GLTF"], root: ["modded", "looks", "My Mod"], dir: ["modded", "looks", "My Mod", "a"] });
  for (const bad of ["modded/looks/hat.glb", "modded/other/x/hat.glb", "looks/modded/x/hat.glb", "modded/looks/x/hat.png", "/modded/looks/x/hat.glb",
    "modded/looks/../x/hat.glb", "modded/looks/x/../hat.glb", "modded/looks/x/./hat.glb", "modded/looks//hat.glb", "modded/looks/x%2fy/hat.glb",
    "modded/looks/x%5cy/hat.glb", "modded/looks/x/%ZZ.glb", "http://e/modded/looks/x/hat.glb", "modded/looks/x\\hat.glb", "modded/looks/x/h\u0001.glb",
    " modded/looks/x/hat.glb", "", null, 7]) expect(MF.modModelPath(bad as any), String(bad)).toBeNull();
});

test("modResource: files beside the model or below its mod's folder; everything else refused, never a path to fetch", () => {
  const where = MF.modModelPath("modded/looks/sleeves/models/sleeve.gltf");
  expect(MF.modResource(where, "bin/sleeve.bin")).toEqual({ path: ["modded", "looks", "sleeves", "models", "bin", "sleeve.bin"] });
  expect(MF.modResource(where, "../tex/white.png")).toEqual({ path: ["modded", "looks", "sleeves", "tex", "white.png"] });
  expect(MF.modResource(where, "./a%20b.png")).toEqual({ path: ["modded", "looks", "sleeves", "models", "a b.png"] });
  expect(MF.urlPath(["modded", "looks", "My Mod", "a#b?.png"])).toBe("modded/looks/My%20Mod/a%23b%3F.png");
  // the fixture's refused uris, from its evil models' folder
  const evil = MF.modModelPath("modded/looks/evil/m0.gltf");
  for (const uri of MOD_EVIL) expect(MF.modResource(evil, uri), uri).toBeNull();
  for (const uri of ["../x.bin", "..", "%2e%2e/x.bin", "a/../../x.bin", "C:/x.bin", "c:x.bin", "blob:http://e/1", "\\\\host\\x", "a\\b.bin", "a%5Cb.bin",
    "a%2F..%2F..%2Fx.bin", "x\u0000.bin", "%00.bin", "javascript:alert(1)", "", " x.bin", null, 3]) expect(MF.modResource(evil, uri as any), String(uri)).toBeNull();
  // up and back down inside the mod's own folder is fine; the folder itself is not a file
  expect(MF.modResource(where, "../models/bin/sleeve.bin")).toEqual({ path: ["modded", "looks", "sleeves", "models", "bin", "sleeve.bin"] });
  expect(MF.modResource(where, "../")).toBeNull();
});

test("data: uris are decoded here (base64 or escaped), never handed on", () => {
  expect(MF.modResource(MF.modModelPath("modded/looks/a/b.glb"), "data:application/octet-stream;base64,AAEC/w==")).toEqual({ data: new Uint8Array([0, 1, 2, 255]) });
  expect(MF.dataUriBytes("data:,a%20b")).toEqual(new TextEncoder().encode("a b"));
  expect(MF.dataUriBytes("data:;base64,AQ I=")).toEqual(new Uint8Array([1, 2]));
  expect(MF.dataUriBytes("data:;base64,***")).toBeNull();
  expect(MF.dataUriBytes("data:no-comma")).toBeNull();
  expect(MF.modResource(MF.modModelPath("modded/looks/a/b.glb"), "data:;base64,***")).toBeNull();
});

test("gltfJson and gltfUris: a .glb's JSON chunk or a .gltf's text; the buffers and images it would read", () => {
  const cm = makeCubeman();
  const hat = MF.gltfJson(cm.files.get(MOD_HAT.url)!);
  expect(hat.asset.version).toBe("2.0");
  expect(MF.gltfUris(hat)).toEqual([]);  // everything inside the .glb
  const sleeve = MF.gltfJson(cm.files.get(MOD_SLEEVE.url)!);
  expect(MF.gltfUris(sleeve)).toEqual([{ kind: "buffer", index: 0, uri: "bin/sleeve.bin" }, { kind: "image", index: 0, uri: "../tex/white.png" }]);
  expect(MF.gltfJson(glb({ asset: { version: "2.0" } }, null))).toEqual({ asset: { version: "2.0" } });
  const broken = glb({ asset: { version: "2.0" } }, null);
  new DataView(broken.buffer).setUint32(8, 1 << 20, true);  // a length past the file
  expect(() => MF.gltfJson(broken)).toThrow(/broken \.glb/);
  expect(() => MF.gltfJson(new Uint8Array([1, 2, 3]))).toThrow();
  expect(MF.gltfUris({ buffers: [{ uri: "a" }, {}, null], images: [{ bufferView: 0 }, { uri: "" }] })).toEqual([{ kind: "buffer", index: 0, uri: "a" }, { kind: "image", index: 1, uri: "" }]);
});

test("joints: nodes named j<index> or j<index>_<slot>, or extras.keen_joint; attach by slot name or j<index> (the cook's rules)", () => {
  expect(MF.jointOfNode("j3", null, 4)).toBe(3);
  expect(MF.jointOfNode("j3_Arm", null, 4)).toBe(3);
  expect(MF.jointOfNode("j03_Arm", null, 4)).toBe(3);
  expect(MF.jointOfNode("j4", null, 4)).toBeNull();  // past the skeleton
  expect(MF.jointOfNode("arm", { keen_joint: 2 }, 4)).toBe(2);
  expect(MF.jointOfNode("arm", { keen_joint: 2.5 }, 4)).toBeNull();
  // the cook's order: the exact name, then keen_joint, then the j<index>_ prefix
  expect(MF.jointOfNode("j3", { keen_joint: 1 }, 4)).toBe(3);
  expect(MF.jointOfNode("j3_Arm", { keen_joint: 1 }, 4)).toBe(1);
  expect(MF.jointOfNode("j3_Arm", { keen_joint: 9 }, 4)).toBeNull();
  for (const bad of ["J3", "j03", "j3x", "j", "xj3_", "joint3"]) expect(MF.jointOfNode(bad, null, 4), bad).toBeNull();
  expect(MF.jointOfNode(undefined, undefined, 4)).toBeNull();
  expect(MF.attachJoint("Head", 120)).toBe(17);
  expect(MF.attachJoint("handPalmR", 120)).toBe(74);
  expect(MF.attachJoint("j2", 4)).toBe(2);
  expect(MF.attachJoint("J2", 4)).toBe(2);
  expect(MF.attachJoint(" j2", 4)).toBeNull();
  expect(MF.attachJoint("Head", 4)).toBeNull();  // the cube-man has 4 joints
  expect(MF.attachJoint("Tail", 120)).toBeNull();
  expect(MF.attachJoint(null, 120)).toBeNull();
  expect(MF.attachJoint("", 120)).toBeNull();
  expect(MF.MOD_LIMITS.textureSide).toBe(1024);
});
