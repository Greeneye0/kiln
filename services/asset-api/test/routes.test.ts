// SPDX-License-Identifier: MIT
import { describe, expect, test } from "bun:test";
import { etagMatches, limitKey } from "../src/api";
import { KINDS } from "../src/kinds";
import { parseAsset, parseRoute, pathAtBuild } from "../src/routes";

const t = (p: string) => {
  const r = parseRoute(p);
  return r.t === "asset" ? `${r.kind}/${r.build}/${r.id}${r.size ? `@${r.size}` : ""}.${r.ext}` : r.t;
};

describe("paths", () => {
  test("the index, health, a kind's builds, a manifest", () => {
    expect(t("/")).toBe("index");
    expect(t("/v1")).toBe("index");
    expect(t("/v1/")).toBe("index");
    expect(t("/v1/health")).toBe("health");
    expect(t("/v1/items")).toBe("builds");
    expect(t("/v1/items/1287369/manifest.json")).toBe("manifest");
    expect(t("/v1/items/latest/manifest.json")).toBe("manifest");
    expect(t("/v1/map-finder")).toBe("builds");
    expect(t("/v1/map-finder/1287369/manifest.json")).toBe("manifest");
    expect(t("/v1/map-finder/latest/manifest.json")).toBe("manifest");
    expect(t("/v1/map-finder-icons")).toBe("builds");
    expect(t("/v1/map-finder-icons/1287369/manifest.json")).toBe("manifest");
    expect(t("/v1/map-finder-icons/latest/manifest.json")).toBe("manifest");
  });

  test("an asset at its full size, a variant, the admin pages' alias", () => {
    expect(t("/v1/items/1287369/Weapon_Sword_T1.webp")).toBe("items/1287369/Weapon_Sword_T1.webp");
    expect(t("/v1/items/1287369/Weapon_Sword_T1@48.webp")).toBe("items/1287369/Weapon_Sword_T1@48.webp");
    expect(t("/v1/items/latest/kiln-storage-terminal.flame-relay.webp")).toBe("items/latest/kiln-storage-terminal.flame-relay.webp");
    expect(t("/v1/items/1287369/icons/Weapon_Sword_T1_icon.webp")).toBe("items/1287369/Weapon_Sword_T1.webp");
    expect(t("/v1/creatures/1287369/Enemy_Fogger_Ranger@128.webp")).toBe("creatures/1287369/Enemy_Fogger_Ranger@128.webp");
    expect(t("/v1/names/1287369/en-us.json")).toBe("names/1287369/en-us.json");
    expect(t("/v1/map-finder/1287369/find.json")).toBe("map-finder/1287369/find.json");
    expect(t("/v1/map-finder/1287369/chests.json")).toBe("map-finder/1287369/chests.json");
    expect(t("/v1/map-finder/1287369/ore.json")).toBe("map-finder/1287369/ore.json");
    expect(t("/v1/map-finder/1287369/pts.bin")).toBe("map-finder/1287369/pts.bin");
    expect(t("/v1/map-finder/latest/pts.bin")).toBe("map-finder/latest/pts.bin");
    expect(t("/v1/map-finder-icons/1287369/p-chest-gold.webp")).toBe("map-finder-icons/1287369/p-chest-gold.webp");
    expect(t("/v1/map-finder-icons/1287369/i-copper-ore.webp")).toBe("map-finder-icons/1287369/i-copper-ore.webp");
  });

  test("map-art: the launcher's map/ layout, path by path, and nothing else", () => {
    for (const p of [
      "gpu/base.bin", "gpu/d/0_0.webp", "gpu/d/9_9.webp", "gpu/f/3_7.webp", "tiles/0/0_0.webp", "tiles/3/9_9.webp",
      "i/g-icon_chest-gold.webp", "i/g-collectionslot_smallFossils.webp", "i/g-mapmarker_waypoint.webp",
      "game/markers.json", "game/lang/de-DE.json", "game/lang/zh-TW.json",
    ]) {
      expect(t(`/v1/map-art/1326332/${p}`)).toBe(`map-art/1326332/${p}`);
      expect(t(`/v1/map-art/latest/${p}`)).toBe(`map-art/latest/${p}`);
    }
    expect(t("/v1/map-art")).toBe("builds");
    expect(t("/v1/map-art/1326332/manifest.json")).toBe("manifest");
    for (const p of [
      // the fonts are never served, under any name or format
      "fonts/harmonique.otf", "fonts/harmonique.webp", "fonts/notoserif-game.ttf", "harmonique.otf", "gpu/base.otf", "i/g-x.woff2",
      // the finder's data and icons are other kinds
      "data/find.json", "data/markers.json", "i/p-chest-gold.webp", "i/i-copper-ore.webp", "i/j-x.webp", "i/x-fog.webp",
      // outside the layout, or not canonical
      "gpu/base", "gpu/base.json.bin", "gpu/d/0.webp", "gpu/d/100_0.webp", "gpu/e/0_0.webp", "gpu/d/0_0/x.webp",
      "tiles/0/0_0", "tiles/00/0_0.webp", "tiles/0/0_0.png", "tiles/a/0_0.webp", "i/g-.webp", "i/g-..a.webp", "i/g-a/b.webp",
      "i/g-a b.webp", "game/markers.bin", "game/lang/de.json", "game/lang/de-DE-x1.json", "game/lang/../markers.json",
      "game/./markers.json", "game//markers.json", "gpu/d/0_0@48.webp", "i.g-x.webp", "x/gpu/base.bin", "manifest.json/x",
      "gpu.d/0_0.webp",
      // one format per path
      "gpu/base.webp", "gpu/d/0_0.bin", "game/markers.webp", "game/lang/de-DE.webp", "tiles/0/0_0.json", "i/g-x.bin",
    ]) expect([p, t(`/v1/map-art/1326332/${p}`)]).toEqual([p, "none"]);
    // other kinds keep their one-segment ids
    expect(t("/v1/map-finder-icons/1287369/i/g-x.webp")).toBe("none");
    expect(t("/v1/items/1287369/gpu/base.webp")).toBe("none");
  });

  test("one URL per picture: the full size has no suffix, unknown sizes and formats are nothing", () => {
    for (const p of [
      "/v1/items/1287369/Weapon_Sword_T1@96.webp",
      "/v1/items/1287369/Weapon_Sword_T1@47.webp",
      "/v1/items/1287369/Weapon_Sword_T1@048.webp",
      "/v1/items/1287369/Weapon_Sword_T1.png",
      "/v1/items/1287369/Weapon_Sword_T1",
      "/v1/names/1287369/en-us@48.json",
      "/v1/names/1287369/EN-US.json",
      "/v1/names/1287369/en-us.webp",
      "/v1/map-finder/1287369/find@48.json",
      "/v1/map-finder/1287369/Find.json",
      "/v1/map-finder/1287369/find.webp",
      "/v1/map-finder/1287369/a.b.json",
      "/v1/map-finder/1287369/a/b.json",
      "/v1/map-finder-icons/1287369/p-chest-gold@48.webp",
      "/v1/map-finder-icons/1287369/i/p-chest-gold.webp",
      "/v1/map-finder-icons/latest/i/x-fog.webp",
      "/v1/map-finder-icons/1287369/i/p-chest-gold@48.webp",
      "/v1/map-finder-icons/1287369/p-chest-gold.png",
      "/v1/map-finder-icons/1287369/i/a/b.webp",
      "/v1/map-finder-icons/1287369/i/../p-chest-gold.webp",
    ]) expect(t(p)).toBe("none");
  });

  test("anything not canonical never reaches the bucket", () => {
    for (const p of [
      "/v2/items",
      "/v1/nope/1/x.webp",
      "/v1/items/abc/x.webp",
      "/v1/items/1287369/..webp",
      "/v1/items/1287369/a..b.webp",
      "/v1/items/1287369/%2e%2e.webp",
      "/v1/items//x.webp",
      "/v1/items/1287369/./x.webp",
      "/v1/items/1287369/a/b.webp",
      "/v1/items/1287369/icons/../x_icon.webp",
      "/v1/items/1287369/" + "a".repeat(161) + ".webp",
      "/v1/items/1287369",
      "/v1/__proto__",
      "/v1/items/1287369/__proto__.webp".replace("__proto__", "-x"),
      "/v1/health/x",
    ]) expect(t(p)).toBe("none");
  });

  test("ids the game uses pass, odd ones do not", () => {
    const items = KINDS.items!;
    expect(parseAsset(items, "54_dungeons_cairnHuge.webp")?.id).toBe("54_dungeons_cairnHuge");
    expect(parseAsset(items, "_060_Prop_Decoration_T5_Door_large_Fallgate_Steel_HASBUGS.webp")?.id).toBe("_060_Prop_Decoration_T5_Door_large_Fallgate_Steel_HASBUGS");
    expect(parseAsset(items, ".hidden.webp")).toBeNull();
    expect(parseAsset(items, "a b.webp")).toBeNull();
  });

  test("the same request at another build", () => {
    expect(pathAtBuild("/v1/items/latest/icons/X_icon.webp", "items", "1287369")).toBe("/v1/items/1287369/icons/X_icon.webp");
    expect(pathAtBuild("/v1/names/999/en-us.json", "names", "1287369")).toBe("/v1/names/1287369/en-us.json");
    expect(pathAtBuild("/v1/map-finder/latest/pts.bin", "map-finder", "1287369")).toBe("/v1/map-finder/1287369/pts.bin");
    expect(pathAtBuild("/v1/map-finder-icons/latest/p-chest-gold.webp", "map-finder-icons", "1287369")).toBe("/v1/map-finder-icons/1287369/p-chest-gold.webp");
    expect(pathAtBuild("/v1/map-art/latest/gpu/d/3_4.webp", "map-art", "1326332")).toBe("/v1/map-art/1326332/gpu/d/3_4.webp");
    expect(pathAtBuild("/v1/map-art/1330000/game/lang/de-DE.json", "map-art", "1326332")).toBe("/v1/map-art/1326332/game/lang/de-DE.json");
  });
});

describe("helpers", () => {
  test("a limit counts an IPv4 address, or an IPv6 /64", () => {
    expect(limitKey("203.0.113.7")).toBe("203.0.113.7");
    expect(limitKey("2001:db8:2d:197:aaaa:bbbb:cccc:dddd")).toBe("2001:db8:2d:197::/64");
    expect(limitKey("2001:db8:2d:197::1")).toBe("2001:db8:2d:197::/64");
    expect(limitKey("2001:0DB8:002D::")).toBe("2001:db8:2d:0::/64");
    expect(limitKey("::1")).toBe("0:0:0:0::/64");
    expect(limitKey(null)).toBe("unknown");
  });

  test("If-None-Match", () => {
    expect(etagMatches('"abc"', '"abc"')).toBe(true);
    expect(etagMatches('W/"abc"', '"abc"')).toBe(true);
    expect(etagMatches('"x", "abc"', '"abc"')).toBe(true);
    expect(etagMatches("*", '"abc"')).toBe(true);
    expect(etagMatches('"abd"', '"abc"')).toBe(false);
    expect(etagMatches(null, '"abc"')).toBe(false);
  });
});

test("the Worker's entry exports only its default (workerd takes every named export for an entrypoint)", async () => {
  const entry = await import("../src/index");
  expect(Object.keys(entry)).toEqual(["default"]);
  expect(typeof entry.default.fetch).toBe("function");
});
