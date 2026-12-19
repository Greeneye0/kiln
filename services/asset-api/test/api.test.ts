// SPDX-License-Identifier: MIT
// The Worker end to end over the in-memory bindings (test/mock.ts): what a browser gets, what reaches the bucket.
import { beforeEach, describe, expect, test } from "bun:test";
import { handle, keptManifests, resetMemo, type Env } from "../src/api";
import { Limiter, MemBucket, MemCache, Points, WaitCtx, env, publish, sha256 } from "./mock";

const HOST = "https://assets.kiln.nexus";
/** gpu/base.bin is a gzip stream the page unpacks itself: served as it is stored. */
const GZIP = new Uint8Array([0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
let bucket: MemBucket, cache: MemCache, ctx: WaitCtx;

async function get(path: string, init: RequestInit & { ip?: string } = {}, e?: Env) {
  const headers = new Headers(init.headers);
  headers.set("CF-Connecting-IP", init.ip ?? "203.0.113.7");
  const res = await handle(new Request(path.startsWith("http") ? path : HOST + path, { ...init, headers }), e ?? env(bucket), ctx, cache);
  await ctx.settle();
  return res;
}

beforeEach(() => {
  resetMemo();
  bucket = new MemBucket();
  cache = new MemCache();
  ctx = new WaitCtx();
  publish(bucket, "items", [
    { build: "1285601", entries: { Old_Item: { data: "old" } } },
    { build: "1287369", entries: { Weapon_Sword_T1: { data: "SWORD96", variants: { "48": "SWORD48" } }, "kiln-storage-terminal.flame-relay": { data: "RELAY" } } },
  ]);
  publish(bucket, "names", [{ build: "1287369", entries: { "en-us": { data: '{"items":{"1":"Sword"}}', ext: "json" } } }]);
  publish(bucket, "map-finder", [{
    build: "1287369",
    entries: {
      find: { data: '{"spawns":{"wolf":{"n":"Wolf","c":1,"o":[0,1]}},"gather":{},"ore":{},"chests":{},"drops":{}}', ext: "json" },
      chests: { data: '{"chests":[],"items":{}}', ext: "json" },
      ore: { data: '{"copper-ore":[[10.5,20.5,100,1,0]]}', ext: "json" },
      pts: { data: new Uint8Array([0x00, 0xff, 0x80, 0xfe]), ext: "bin" },
    },
  }]);
  publish(bucket, "map-finder-icons", [{
    build: "1287369",
    entries: {
      "p-chest-gold": { data: "CHESTGOLD" },
      "i-copper-ore": { data: "COPPERORE" },
    },
  }]);
  // the admin map's art at one game build, path by path as the launcher's map/ folder (synthetic bytes)
  publish(bucket, "map-art", [{
    build: "1326332",
    entries: {
      "gpu/base": { data: GZIP, ext: "bin" },
      "gpu/d/0_0": { data: "DETAIL00" },
      "gpu/f/9_9": { data: "FOG99" },
      "tiles/0/0_0": { data: "TILE000" },
      "tiles/3/9_9": { data: "TILE399" },
      "i/g-icon_chest-gold": { data: "GCHESTGOLD" },
      "i/g-mapmarker_waypoint": { data: "GWAYPOINT" },
      "game/markers": { data: '{"format":1,"source":"game","build":"1326332","cats":[],"points":[],"labels":[]}', ext: "json" },
      "game/lang/de-DE": { data: '{"cats":[],"points":[],"labels":[]}', ext: "json" },
    },
  }]);
});

describe("assets", () => {
  test("an icon: its bytes, immutable, its content as ETag, open to every origin", async () => {
    const r = await get("/v1/items/1287369/Weapon_Sword_T1.webp");
    expect(r.status).toBe(200);
    expect(await r.text()).toBe("SWORD96");
    expect(r.headers.get("Content-Type")).toBe("image/webp");
    expect(r.headers.get("Cache-Control")).toBe("public, max-age=31536000, immutable");
    expect(r.headers.get("ETag")).toBe(`"${sha256("SWORD96")}"`);
    expect(r.headers.get("Access-Control-Allow-Origin")).toBe("*");
    expect(r.headers.get("X-Content-Type-Options")).toBe("nosniff");
    expect(r.headers.get("Cross-Origin-Resource-Policy")).toBe("cross-origin");
    expect(r.headers.get("Kiln-Asset-Build")).toBe("1287369");
    expect(r.headers.get("Set-Cookie")).toBeNull();
  });

  test("the admin pages' alias and a size variant", async () => {
    expect(await (await get("/v1/items/1287369/icons/Weapon_Sword_T1_icon.webp")).text()).toBe("SWORD96");
    expect(await (await get("/v1/items/1287369/Weapon_Sword_T1@48.webp")).text()).toBe("SWORD48");
    expect((await get("/v1/items/1287369/kiln-storage-terminal.flame-relay@48.webp")).status).toBe(404);
  });

  test("a second request is the edge cache's: the bucket is not asked again, a query string changes nothing", async () => {
    await get("/v1/items/1287369/Weapon_Sword_T1.webp");
    const gets = bucket.gets;
    const again = await get("/v1/items/1287369/Weapon_Sword_T1.webp?bust=1");
    expect(await again.text()).toBe("SWORD96");
    expect(bucket.gets).toBe(gets);
    expect(cache.entries.size).toBe(1);
  });

  test("If-None-Match gives 304 from the bucket and from the cache", async () => {
    const tag = `"${sha256("SWORD96")}"`;
    const first = await get("/v1/items/1287369/Weapon_Sword_T1.webp", { headers: { "If-None-Match": tag } });
    expect(first.status).toBe(304);
    expect(first.headers.get("ETag")).toBe(tag);
    expect(await first.text()).toBe("");
    const second = await get("/v1/items/1287369/Weapon_Sword_T1.webp", { headers: { "If-None-Match": `W/${tag}` } });
    expect(second.status).toBe(304);
    expect(second.headers.get("Cache-Control")).toContain("immutable");
  });

  test("HEAD: the headers without the body", async () => {
    const r = await get("/v1/items/1287369/Weapon_Sword_T1.webp", { method: "HEAD" });
    expect(r.status).toBe(200);
    expect(r.headers.get("Content-Length")).toBe("7");
    expect(await r.text()).toBe("");
  });

  test("an id the build does not have: 404, short-cached, and the next one costs the bucket nothing", async () => {
    const r = await get("/v1/items/1287369/No_Such_Item.webp");
    expect(r.status).toBe(404);
    expect(r.headers.get("Cache-Control")).toBe("public, max-age=60");
    expect((await r.json()).error).toBe("no_asset");
    const gets = bucket.gets;
    await get("/v1/items/1287369/No_Such_Item.webp");
    expect(bucket.gets).toBe(gets);
  });

  test("names are JSON", async () => {
    const r = await get("/v1/names/1287369/en-us.json");
    expect(r.headers.get("Content-Type")).toBe("application/json; charset=utf-8");
    expect((await r.json()).items["1"]).toBe("Sword");
  });

  test("map-finder serves both JSON and binary assets in one build, with strict extension matching", async () => {
    const find = await get("/v1/map-finder/1287369/find.json");
    expect(find.status).toBe(200);
    expect(find.headers.get("Content-Type")).toBe("application/json; charset=utf-8");
    expect(find.headers.get("Cache-Control")).toBe("public, max-age=31536000, immutable");
    expect(find.headers.get("Access-Control-Allow-Origin")).toBe("*");
    expect(find.headers.get("Kiln-Asset-Build")).toBe("1287369");
    expect((await find.json()).spawns.wolf.n).toBe("Wolf");

    const ptsBytes = new Uint8Array([0x00, 0xff, 0x80, 0xfe]);
    const pts = await get("/v1/map-finder/1287369/pts.bin");
    expect(pts.status).toBe(200);
    expect(pts.headers.get("Content-Type")).toBe("application/octet-stream");
    expect(pts.headers.get("Content-Length")).toBe("4");
    expect(pts.headers.get("Cache-Control")).toBe("public, max-age=31536000, immutable");
    expect(pts.headers.get("ETag")).toBe(`"${sha256(ptsBytes)}"`);
    expect(pts.headers.get("Access-Control-Allow-Origin")).toBe("*");
    expect(new Uint8Array(await pts.arrayBuffer())).toEqual(ptsBytes);

    const head = await get("/v1/map-finder/1287369/pts.bin", { method: "HEAD" });
    expect(head.status).toBe(200);
    expect(head.headers.get("Content-Type")).toBe("application/octet-stream");
    expect(head.headers.get("Content-Length")).toBe("4");
    expect(await head.text()).toBe("");

    const notMod = await get("/v1/map-finder/1287369/pts.bin", { headers: { "If-None-Match": `"${sha256(ptsBytes)}"` } });
    expect(notMod.status).toBe(304);

    // wrong extension for an existing id in a multi-extension kind must 404
    expect((await get("/v1/map-finder/1287369/find.bin")).status).toBe(404);
    expect((await get("/v1/map-finder/1287369/pts.json")).status).toBe(404);
  });

  test("map-finder latest and unknown-build redirects work for manifest, json and bin", async () => {
    const rBin = await get("/v1/map-finder/latest/pts.bin");
    expect(rBin.status).toBe(302);
    expect(rBin.headers.get("Location")).toBe("/v1/map-finder/1287369/pts.bin");
    expect(rBin.headers.get("Cache-Control")).toBe("public, max-age=60");
    expect(rBin.headers.get("Kiln-Asset-Build")).toBe("1287369");

    const rJson = await get("/v1/map-finder/latest/find.json");
    expect(rJson.status).toBe(302);
    expect(rJson.headers.get("Location")).toBe("/v1/map-finder/1287369/find.json");

    const rMan = await get("/v1/map-finder/latest/manifest.json");
    expect(rMan.status).toBe(302);
    expect(rMan.headers.get("Location")).toBe("/v1/map-finder/1287369/manifest.json");

    const rFallback = await get("/v1/map-finder/1290000/ore.json");
    expect(rFallback.status).toBe(302);
    expect(rFallback.headers.get("Location")).toBe("/v1/map-finder/1287369/ore.json");
    expect(rFallback.headers.get("Kiln-Asset-Fallback")).toBe("latest");
  });

  test("map-finder-icons serves one URL per icon (no i/ alias) and latest redirects", async () => {
    const direct = await get("/v1/map-finder-icons/1287369/p-chest-gold.webp");
    expect(direct.status).toBe(200);
    expect(await direct.text()).toBe("CHESTGOLD");
    expect(direct.headers.get("Content-Type")).toBe("image/webp");
    expect(direct.headers.get("Cache-Control")).toBe("public, max-age=31536000, immutable");
    expect(direct.headers.get("ETag")).toBe(`"${sha256("CHESTGOLD")}"`);
    expect(direct.headers.get("Access-Control-Allow-Origin")).toBe("*");
    expect(direct.headers.get("Kiln-Asset-Build")).toBe("1287369");

    expect((await get("/v1/map-finder-icons/1287369/i/p-chest-gold.webp")).status).toBe(404);

    const latestDirect = await get("/v1/map-finder-icons/latest/i-copper-ore.webp");
    expect(latestDirect.status).toBe(302);
    expect(latestDirect.headers.get("Location")).toBe("/v1/map-finder-icons/1287369/i-copper-ore.webp");

    expect((await get("/v1/map-finder-icons/latest/i/i-copper-ore.webp")).status).toBe(404);
  });
});

describe("map-art", () => {
  test("the map art by its paths in the launcher's layout: relief, tiles, icons, markers, texts", async () => {
    const base = await get("/v1/map-art/1326332/gpu/base.bin");
    expect(base.status).toBe(200);
    expect(new Uint8Array(await base.arrayBuffer())).toEqual(GZIP);
    expect(base.headers.get("Content-Type")).toBe("application/octet-stream");
    // never Content-Encoding: the page reads the gzip stream itself (DecompressionStream)
    expect(base.headers.get("Content-Encoding")).toBeNull();
    expect(base.headers.get("Cache-Control")).toBe("public, max-age=31536000, immutable");
    expect(base.headers.get("Access-Control-Allow-Origin")).toBe("*");
    expect(base.headers.get("Kiln-Asset-Build")).toBe("1326332");
    for (const [path, body, type] of [
      ["gpu/d/0_0.webp", "DETAIL00", "image/webp"],
      ["gpu/f/9_9.webp", "FOG99", "image/webp"],
      ["tiles/0/0_0.webp", "TILE000", "image/webp"],
      ["tiles/3/9_9.webp", "TILE399", "image/webp"],
      ["i/g-icon_chest-gold.webp", "GCHESTGOLD", "image/webp"],
      ["game/lang/de-DE.json", '{"cats":[],"points":[],"labels":[]}', "application/json; charset=utf-8"],
    ] as const) {
      const r = await get(`/v1/map-art/1326332/${path}`);
      expect([path, r.status, await r.text(), r.headers.get("Content-Type")]).toEqual([path, 200, body, type]);
      expect(r.headers.get("ETag")).toBe(`"${sha256(body)}"`);
    }
    expect((await (await get("/v1/map-art/1326332/game/markers.json")).json()).build).toBe("1326332");
  });

  test("latest and a build without a pack go to the latest build, the fallback said in a header", async () => {
    const latest = await get("/v1/map-art/latest/gpu/d/0_0.webp");
    expect(latest.status).toBe(302);
    expect(latest.headers.get("Location")).toBe("/v1/map-art/1326332/gpu/d/0_0.webp");
    expect(latest.headers.get("Kiln-Asset-Build")).toBe("1326332");
    expect(latest.headers.get("Kiln-Asset-Fallback")).toBeNull();
    const other = await get("/v1/map-art/1330000/gpu/d/0_0.webp");
    expect(other.status).toBe(302);
    expect(other.headers.get("Location")).toBe("/v1/map-art/1326332/gpu/d/0_0.webp");
    expect(other.headers.get("Kiln-Asset-Fallback")).toBe("latest");
    expect(other.headers.get("Cache-Control")).toBe("public, max-age=300");
    // the page reads both headers across origins
    expect(other.headers.get("Access-Control-Expose-Headers")).toContain("Kiln-Asset-Build");
    expect(other.headers.get("Access-Control-Expose-Headers")).toContain("Kiln-Asset-Fallback");
    // `latest` is cached briefly (a new build is picked up within a minute), a concrete build's files and manifest a year
    expect(latest.headers.get("Cache-Control")).toBe("public, max-age=60");
    const man = await get("/v1/map-art/1326332/manifest.json");
    expect([man.status, man.headers.get("Cache-Control")]).toEqual([200, "public, max-age=31536000, immutable"]);
    // the page's probe is a HEAD: redirected the same way, and answered without a body at the build
    const headLatest = await get("/v1/map-art/latest/gpu/d/0_0.webp", { method: "HEAD" });
    expect([headLatest.status, headLatest.headers.get("Location"), await headLatest.text()]).toEqual([302, "/v1/map-art/1326332/gpu/d/0_0.webp", ""]);
    const head = await get("/v1/map-art/1326332/gpu/d/0_0.webp", { method: "HEAD" });
    expect([head.status, await head.text(), head.headers.get("Content-Type")]).toEqual([200, "", "image/webp"]);
  });

  test("its redirects stay on the API: a path of this kind at the latest build, never another site", async () => {
    for (const p of ["latest/gpu/base.bin", "latest/game/lang/de-DE.json", "1330000/tiles/3/9_9.webp", "999/i/g-icon_chest-gold.webp", "latest/manifest.json"]) {
      const r = await get(`/v1/map-art/${p}`);
      const to = r.headers.get("Location") ?? "";
      expect([p, r.status]).toEqual([p, 302]);
      expect(to.startsWith("/v1/map-art/1326332/") && !to.startsWith("//") && !to.includes("..")).toBe(true);
      expect(to).toBe(`/v1/map-art/1326332/${p.slice(p.indexOf("/") + 1)}`);
    }
    // a path that is not one of the kind's is a 404 at `latest` too (no redirect to follow)
    for (const p of ["latest/fonts/harmonique.otf", "latest//assets.example/x.webp", "latest/game/markers.bin"]) {
      expect([p, (await get(`/v1/map-art/${p}`)).status]).toEqual([p, 404]);
    }
  });

  test("never the fonts, the finder's data or icons, or a path outside the layout; none reaches the bucket", async () => {
    const gets = bucket.gets;
    for (const p of [
      "fonts/harmonique.otf", "fonts/notoserif-game.ttf", "fonts/harmonique.webp", "fonts/x.woff2", "gpu/base.otf",
      "data/find.json", "data/markers.json", "i/p-chest-gold.webp", "i/i-copper-ore.webp", "i/x-fog.webp",
      "gpu/x/0_0.webp", "gpu/d/0_0_0.webp", "tiles/10/0_0.webp", "tiles/0/a_b.webp", "game/other.json", "game/lang/de-DE/x.json",
      "i/g-..x.webp", "i/g-a/b.webp", "gpu/d/0_0@48.webp", "manifest/x.json", ".source.json",
    ]) {
      const r = await get(`/v1/map-art/1326332/${p}`);
      expect([p, r.status]).toEqual([p, 404]);
    }
    expect(bucket.gets).toBe(gets);
  });

  test("one format per path: the right path with another extension is a 404 that never reaches the bucket", async () => {
    const gets = bucket.gets;
    for (const p of ["gpu/base.webp", "gpu/base.json", "gpu/d/0_0.bin", "game/markers.webp", "game/markers.bin", "tiles/0/0_0.json", "i/g-icon_chest-gold.json"]) {
      expect([p, (await get(`/v1/map-art/1326332/${p}`)).status]).toEqual([p, 404]);
    }
    expect(bucket.gets).toBe(gets);
  });

  test("its description: paths, formats, and what it never serves", async () => {
    const k = await (await get("/v1/map-art")).json();
    expect(k.latest).toBe("1326332");
    expect(k.formats).toEqual(["webp", "bin", "json"]);
    expect(k.paths.asset).toBe("/v1/map-art/<build>/<path>.<format>");
    expect(k.paths.variant).toBeUndefined();
    expect(k.never).toContain("fonts");
    expect(k.credits).toBeUndefined();
  });
});

describe("builds", () => {
  test("latest redirects to the latest build, briefly cached", async () => {
    const r = await get("/v1/items/latest/icons/Weapon_Sword_T1_icon.webp");
    expect(r.status).toBe(302);
    expect(r.headers.get("Location")).toBe("/v1/items/1287369/icons/Weapon_Sword_T1_icon.webp");
    expect(r.headers.get("Cache-Control")).toBe("public, max-age=60");
  });

  test("a build without a pack redirects to the latest one and says so", async () => {
    const r = await get("/v1/items/1290000/Weapon_Sword_T1.webp");
    expect(r.status).toBe(302);
    expect(r.headers.get("Location")).toBe("/v1/items/1287369/Weapon_Sword_T1.webp");
    expect(r.headers.get("Kiln-Asset-Fallback")).toBe("latest");
    expect(r.headers.get("Cache-Control")).toBe("public, max-age=300");
  });

  test("an older published build is still served as it was", async () => {
    expect(await (await get("/v1/items/1285601/Old_Item.webp")).text()).toBe("old");
    expect((await get("/v1/items/1287369/Old_Item.webp")).status).toBe(404);
  });

  test("a kind with nothing published", async () => {
    const r = await get("/v1/creatures/1287369/Enemy_Fogger_Ranger.webp");
    expect(r.status).toBe(404);
    expect((await r.json()).error).toBe("not_published");
  });

  test("the manifest and the builds list", async () => {
    const m = await get("/v1/items/1287369/manifest.json");
    expect(m.status).toBe(200);
    expect(m.headers.get("Cache-Control")).toContain("immutable");
    const doc = await m.json();
    expect(doc.entries.Weapon_Sword_T1.variants["48"].sha256).toBe(sha256("SWORD48"));
    expect(m.headers.get("ETag")).toMatch(/^"[0-9a-f]{64}"$/);
    const b = await (await get("/v1/items")).json();
    expect(b.latest).toBe("1287369");
    expect(b.builds.map((x: { build: string }) => x.build)).toEqual(["1285601", "1287369"]);
    expect(b.sizes).toEqual([96, 48]);
  });
});

describe("the service", () => {
  test("the index names every kind and that kiln.nexus is not Nexus Mods", async () => {
    const r = await get("/");
    const d = await r.json();
    expect(d.kinds.map((k: { kind: string }) => k.kind)).toEqual(["items", "creatures", "names", "map-finder", "map-finder-icons", "map-art"]);
    const mf = d.kinds.find((k: { kind: string }) => k.kind === "map-finder");
    expect(mf.formats).toEqual(["json", "bin"]);
    expect(mf.sizes).toEqual([]);
    expect(mf.paths.variant).toBeUndefined();
    const mfi = d.kinds.find((k: { kind: string }) => k.kind === "map-finder-icons");
    expect(mfi.formats).toEqual(["webp"]);
    expect(mfi.sizes).toEqual([]);
    expect(mfi.paths.variant).toBeUndefined();
    // the Interactive Map's data goes out with its MIT notice in full (the repo's copy of its licence), the game's own
    // kinds have none
    const licence = await Bun.file(`${import.meta.dir}/../../../licenses/Enshrouded-Interactive-Map-LICENSE.txt`).text();
    for (const k of [mf, mfi]) expect(k.credits).toEqual([{ source: "Enshrouded Interactive Map, by Nicolas Ferreira", url: "https://github.com/nicolasferreiraxn/Enshrouded-Interactive-Map", licence: "MIT", notice: licence }]);
    expect(d.kinds.find((k: { kind: string }) => k.kind === "items").credits).toBeUndefined();
    const builds = await (await get("/v1/map-finder-icons")).json();
    expect(builds.credits[0].notice).toContain("Copyright (c) 2026 Nicolas Ferreira");
    expect(d.notice).toContain("no affiliation with Nexus Mods");
    expect(r.headers.get("Content-Type")).toContain("application/json");
  });

  test("CORS preflight, other methods refused", async () => {
    const o = await get("/v1/items/1287369/Weapon_Sword_T1.webp", { method: "OPTIONS" });
    expect(o.status).toBe(204);
    expect(o.headers.get("Access-Control-Allow-Methods")).toBe("GET, HEAD, OPTIONS");
    expect(o.headers.get("Access-Control-Allow-Headers")).toContain("If-None-Match");
    const p = await get("/v1/items/1287369/Weapon_Sword_T1.webp", { method: "POST", body: "x" });
    expect(p.status).toBe(405);
    expect(p.headers.get("Allow")).toBe("GET, HEAD, OPTIONS");
  });

  test("plain http goes to https", async () => {
    const r = await get("http://assets.kiln.nexus/v1/items", {}, { BUCKET: bucket });
    expect(r.status).toBe(302);
    expect(r.headers.get("Location")).toBe("https://assets.kiln.nexus/v1/items");
  });

  test("preflight, method refusals and redirects share the address budget", async () => {
    const e = env(bucket, { LIMIT_ALL: new Limiter(3) });
    expect((await get("/", { method: "OPTIONS" }, e)).status).toBe(204);
    expect((await get("/", { method: "POST" }, e)).status).toBe(405);
    expect((await get("http://assets.kiln.nexus/", {}, { ...e, ALLOW_HTTP: "0" })).status).toBe(302);
    expect((await get("/", {}, e)).status).toBe(429);
    expect(bucket.gets).toBe(0);
  });

  test("per-address limits: 429 with Retry-After; cache hits do not count against the bucket's limit", async () => {
    const e = env(bucket, { LIMIT_ALL: new Limiter(5), LIMIT_MISS: new Limiter(1) });
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, e)).status).toBe(200);
    // a hit: fine although the miss limit is used up
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, e)).status).toBe(200);
    const miss = await get("/v1/items/1287369/Weapon_Sword_T1@48.webp", {}, e);
    expect(miss.status).toBe(429);
    expect(miss.headers.get("Retry-After")).toBe("60");
    expect(miss.headers.get("Cache-Control")).toBe("no-store");
    // another address has its own count
    expect((await get("/v1/items/1287369/Weapon_Sword_T1@48.webp", { ip: "198.51.100.1" }, e)).status).toBe(200);
    for (let i = 0; i < 3; i++) await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, e);
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, e)).status).toBe(429);
    expect(cache.entries.size).toBe(2);
  });

  test("health: the bucket's answer, never cached", async () => {
    const ok = await get("/v1/health");
    expect(ok.status).toBe(200);
    const body = await ok.json();
    expect(body.storage).toBe("ok");
    expect(body.kinds).toEqual(["items", "creatures", "names", "map-finder", "map-finder-icons", "map-art"]);
    expect(ok.headers.get("Cache-Control")).toBe("no-store");
    bucket.fail = true;
    // a new isolate (or 10 s later): the bucket is asked again
    resetMemo();
    const down = await get("/v1/health");
    expect(down.status).toBe(503);
  });

  test("health asks the bucket at most once per isolate in 10 s (it cannot be used to make R2 reads)", async () => {
    for (let i = 0; i < 5; i++) expect((await get("/v1/health", { ip: `198.51.100.${i}` })).status).toBe(200);
    expect(bucket.heads).toBe(1);
  });

  test("a bucket that fails: 502, nothing cached", async () => {
    bucket.fail = true;
    const r = await get("/v1/items/1287369/Weapon_Sword_T1.webp");
    expect(r.status).toBe(502);
    expect(r.headers.get("Cache-Control")).toBe("no-store");
    expect(cache.entries.size).toBe(0);
    bucket.fail = false;
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp")).status).toBe(200);
  });

  test("a manifest naming a blob that is not there is the bucket's fault (502), not the client's", async () => {
    for (const k of [...bucket.objects.keys()]) if (k === `blobs/${sha256("RELAY")}.webp`) bucket.objects.delete(k);
    const r = await get("/v1/items/1287369/kiln-storage-terminal.flame-relay.webp");
    expect(r.status).toBe(502);
    expect((await r.json()).error).toBe("bad_store");
  });

  test("a listed manifest that was missing is read again once it is there (an isolate never keeps the miss)", async () => {
    const key = "v1/items/1287369/manifest.json";
    const saved = bucket.objects.get(key)!;
    bucket.objects.delete(key);
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp")).status).toBe(502);
    bucket.objects.set(key, saved);
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp")).status).toBe(200);
  });

  test("a manifest for another build or kind is refused", async () => {
    bucket.put("v1/items/1287369/manifest.json", JSON.stringify({ format: 1, kind: "items", build: "1", generated: "", entries: {} }));
    expect((await get("/v1/items/1287369/Weapon_Sword_T1.webp")).status).toBe(502);
  });

  test("metrics: one data point per request, with no address in it", async () => {
    const m = new Points();
    await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, env(bucket, { METRICS: m }));
    await get("/v1/items/1287369/Weapon_Sword_T1.webp", {}, env(bucket, { METRICS: m }));
    expect(m.points.length).toBe(2);
    expect(m.points[0]!.blobs!.slice(0, 5)).toEqual(["asset", "items", "1287369", "200", "miss"]);
    expect(m.points[1]!.blobs![4]).toBe("hit");
    expect(JSON.stringify(m.points)).not.toContain("203.0.113.7");
  });
});

describe("isolate memory", () => {
  test("manifests kept: the eight last asked, and never more bytes than the budget (16 MiB)", async () => {
    const builds = Array.from({ length: 9 }, (_, i) => ({ build: String(1300000 + i), entries: { X: { data: `x${i}` } } }));
    publish(bucket, "items", builds);
    for (const b of builds) expect((await get(`/v1/items/${b.build}/manifest.json`)).status).toBe(200);
    expect(keptManifests()).toEqual(builds.slice(1).map((b) => `v1/items/${b.build}/manifest.json`));
    // three manifests of 6 MiB (a kind may have up to 8): 18 MiB is over the budget, so the oldest goes
    resetMemo();
    cache = new MemCache();
    const big = builds.slice(0, 3).map((b) => b.build);
    for (const b of big) {
      const text = JSON.stringify({ format: 1, kind: "items", build: b, generated: "2026-11-29T00:00:00Z", entries: {}, pad: "x".repeat(6 << 20) });
      bucket.put(`v1/items/${b}/manifest.json`, text, { sha256: sha256(text) });
    }
    for (const b of big) expect((await get(`/v1/items/${b}/manifest.json`)).status).toBe(200);
    expect(keptManifests()).toEqual(big.slice(1).map((b) => `v1/items/${b}/manifest.json`));
  });
});
