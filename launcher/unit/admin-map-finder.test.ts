// The admin map's "Find & filter" sources (src/admin/map/finder.ts, 0.2.0-dev.33.18): the map art's own copy first,
// else the host's asset API (AdminHost.mapFinderRoot / mapFinderIconsRoot) pinned to the build its redirect lands on;
// the URLs an icon is tried at (the chests' game-art pins first); names that cannot be file names are never fetched.
// The map itself (fallback dots on the canvas, the panel's icons): tests/admin-map-finder.spec.ts.
//   bun test unit/admin-map-finder.test.ts
import { describe, expect, test } from "bun:test";
import { DEAD_MS, FindError, chestIconUrls, deadIcon, finderIconUrls, forgetDeadIcons, iconName, iconUrls, liveIconUrls, loadFindData, pinnedBase, rootOf, shapeFind, type FindSource } from "../src/admin/map/finder";

const API = "https://assets.kiln.nexus/v1/";
const FIND = { spawns: { wolf: { n: "Wolf", c: 2, img: "p-creature-wolf.webp", o: [0, 2] } }, gather: {}, ore: {}, chests: { sword: { n: "Sword", c: 1, img: "i-sword.webp", g: "Weapons" } }, drops: { Fang: { by: ["wolf"], img: "j-fang.webp" } } };

/** A response as fetch gives it: `url` is where it ended after redirects. */
function res(body: string | null, status = 200, type = "application/json", url = ""): Response {
  const r = new Response(body, { status, headers: { "content-type": type } });
  Object.defineProperty(r, "url", { value: url });
  return r;
}

/** A fake fetch answering by URL (absent: 404), keeping every call. */
function fakeFetch(answers: Record<string, () => Response>) {
  const calls: { url: string; init?: RequestInit }[] = [];
  const get = (async (url: string, init?: RequestInit) => {
    calls.push({ url, init });
    const a = answers[url];
    return a ? a() : res("", 404, "text/plain", url);
  }) as unknown as typeof fetch;
  return { get, calls };
}

describe("icon names and URLs", () => {
  test("only file names are fetched: no paths, no `..`, no markup", () => {
    expect(iconName("p-creature-wolf.webp")).toBe("p-creature-wolf.webp");
    expect(iconName("g-mapmarker_waypoint.webp")).toBe("g-mapmarker_waypoint.webp");
    for (const bad of ["../x.webp", "a/b.webp", "x..webp", "\"><img src=x onerror=alert(1)>", "https://evil.test/x.webp", "", ".hidden", 7, null, undefined])
      expect(iconName(bad)).toBeNull();
    expect(iconUrls(["/a/", "/b/"], "../x.webp")).toEqual([]);
    expect(iconUrls(["/a/", "/b/", "/a/"], "x.webp")).toEqual(["/a/x.webp", "/b/x.webp"]);
  });

  test("a chest's pin: the game art's g-icon_chest first, then the finder's p-chest where its icons are", () => {
    const remote: FindSource = { data: `${API}map-finder/1287369/`, remote: true, icons: [`${API}map-finder-icons/1287369/`, "/art/map/i/"] };
    expect(chestIconUrls("/art/map/", remote, 1)).toEqual([
      "/art/map/i/g-icon_chest-gold.webp", `${API}map-finder-icons/1287369/p-chest-gold.webp`, "/art/map/i/p-chest-gold.webp",
    ]);
    const local: FindSource = { data: "/art/map/data/", remote: false, icons: ["/art/map/i/"] };
    expect(chestIconUrls("/art/map/", local, 2)).toEqual(["/art/map/i/g-icon_chest-silver.webp", "/art/map/i/p-chest-silver.webp"]);
    // anything but gold and silver is a wooden chest, as the tooltip's name says
    expect(chestIconUrls("/art/map/", null, 9)).toEqual(["/art/map/i/g-icon_chest-wood.webp"]);
    expect(finderIconUrls(null, "p-x.webp")).toEqual([]);
  });

  test("an icon URL that failed is not asked again for a while, anywhere on the page; Try again forgets them", () => {
    forgetDeadIcons();
    const urls = ["/art/map/i/x.webp", `${API}map-finder-icons/1287369/x.webp`];
    expect(liveIconUrls(urls, 1000)).toEqual(urls);
    deadIcon(urls[0]!, 1000);
    expect(liveIconUrls(urls, 2000)).toEqual([urls[1]]);
    deadIcon(urls[1]!, 2000);
    expect(liveIconUrls(urls, 3000)).toEqual([]);
    // after DEAD_MS each may be asked once more
    expect(liveIconUrls(urls, 1000 + DEAD_MS)).toEqual([urls[0]]);
    forgetDeadIcons();
    expect(liveIconUrls(urls, 3000)).toEqual(urls);
  });

  test("a base is pinned to where its redirect landed, on the same site only", () => {
    const asked = `${API}map-finder/latest/`;
    expect(pinnedBase(asked, `${API}map-finder/1287369/find.json`, "find.json")).toBe(`${API}map-finder/1287369/`);
    expect(pinnedBase(asked, "", "find.json")).toBe(asked);
    expect(pinnedBase(asked, "https://elsewhere.test/v1/map-finder/1/find.json", "find.json")).toBe(asked);
    expect(pinnedBase(asked, `${API}map-finder/1287369/ore.json`, "find.json")).toBe(asked);
    expect(rootOf("https://x.test/a")).toBe("https://x.test/a/");
    expect(rootOf(undefined)).toBeNull();
  });
});

describe("where the finder's data comes from", () => {
  test("the map art's own copy first: no request to the asset API, its icons before the API's", async () => {
    const { get, calls } = fakeFetch({ "/art/map/data/find.json": () => res(JSON.stringify(FIND)) });
    const { F, src } = await loadFindData("/art/map/", { data: `${API}map-finder/latest/`, icons: `${API}map-finder-icons/latest/` }, get);
    expect(F.spawns.wolf.n).toBe("Wolf");
    expect(src).toEqual({ data: "/art/map/data/", remote: false, icons: ["/art/map/i/", `${API}map-finder-icons/latest/`] });
    expect(calls.map((c) => c.url)).toEqual(["/art/map/data/find.json"]);
  });

  test("without a copy: the host's asset API, pinned to the build `latest` redirects to, its icons first", async () => {
    const { get, calls } = fakeFetch({
      "/art/map/data/find.json": () => res("<!doctype html>", 200, "text/html"), // a dev server's page, not the data
      [`${API}map-finder/latest/find.json`]: () => res(JSON.stringify(FIND), 200, "application/json; charset=utf-8", `${API}map-finder/1287369/find.json`),
      [`${API}map-finder-icons/latest/p-creature-wolf.webp`]: () => res(null, 200, "image/webp", `${API}map-finder-icons/1287369/p-creature-wolf.webp`),
    });
    const { F, src } = await loadFindData("/art/map/", { data: `${API}map-finder/latest`, icons: `${API}map-finder-icons/latest/` }, get);
    expect(F.drops.Fang.by).toEqual(["wolf"]);
    expect(src).toEqual({ data: `${API}map-finder/1287369/`, remote: true, icons: [`${API}map-finder-icons/1287369/`, "/art/map/i/"] });
    expect(finderIconUrls(src, "p-creature-wolf.webp")[0]).toBe(`${API}map-finder-icons/1287369/p-creature-wolf.webp`);
    // the API is asked without cookies or a referrer; the icons' base is pinned with one HEAD
    const api = calls.filter((c) => c.url.startsWith(API));
    expect(api.map((c) => [c.url, c.init?.method ?? "GET"])).toEqual([
      [`${API}map-finder/latest/find.json`, "GET"], [`${API}map-finder-icons/latest/p-creature-wolf.webp`, "HEAD"],
    ]);
    for (const c of api) expect([c.init?.credentials, c.init?.referrerPolicy]).toEqual(["omit", "no-referrer"]);
  });

  test("an icons base whose probe fails stays as the host gave it", async () => {
    const { get } = fakeFetch({ [`${API}map-finder/1287369/find.json`]: () => res(JSON.stringify(FIND)) });
    const { src } = await loadFindData("/art/map/", { data: `${API}map-finder/1287369/`, icons: `${API}map-finder-icons/1287369/` }, get);
    expect(src.icons).toEqual([`${API}map-finder-icons/1287369/`, "/art/map/i/"]);
    const none = await loadFindData("/art/map/", { data: `${API}map-finder/1287369/` }, get);
    expect(none.src.icons).toEqual(["/art/map/i/"]);
  });

  test("neither has it: rejected with what was missing (the Find tab says the data is missing)", async () => {
    const { get } = fakeFetch({});
    await expect(loadFindData("/art/map/", {}, get)).rejects.toThrow("data/find.json: 404");
    await expect(loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, get)).rejects.toThrow("find.json: 404");
    const bad = fakeFetch({ [`${API}map-finder/latest/find.json`]: () => res(JSON.stringify({ error: "not_found" })) });
    await expect(loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, bad.get)).rejects.toThrow("not finder data");
    // no local copy and no API: "missing"; an API that did not answer with the data: "unreachable" (with Try again)
    const why = (p: Promise<unknown>) => p.then(() => "loaded", (e) => (e instanceof FindError ? e.problem : `other: ${e}`));
    expect(await why(loadFindData("/art/map/", {}, get))).toBe("missing");
    expect(await why(loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, get))).toBe("unreachable");
    expect(await why(loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, bad.get))).toBe("unreachable");
  });

  test("offline or a hung connection: unreachable, never Loading… for ever", async () => {
    const offline = (async (url: string) => {
      if (url.startsWith(API)) throw new TypeError("Failed to fetch");
      return res("", 404, "text/plain", url);
    }) as unknown as typeof fetch;
    await expect(loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, offline)).rejects.toThrow("find.json: Failed to fetch");
    // an answer that never comes is given up on (an abort), and so is a HEAD probe that hangs (the base stays unpinned)
    const hang = (init?: RequestInit) => new Promise<Response>((_, reject) => init?.signal?.addEventListener("abort", () => reject(Object.assign(new Error("aborted"), { name: "AbortError" }))));
    const hung = (async (url: string, init?: RequestInit) => (url.startsWith(API) ? hang(init) : res("", 404, "text/plain", url))) as unknown as typeof fetch;
    const t0 = Date.now();
    const e = await loadFindData("/art/map/", { data: `${API}map-finder/latest/` }, hung, { find: 50, probe: 50 }).catch((x) => x);
    expect(e).toBeInstanceOf(FindError);
    expect((e as FindError).problem).toBe("unreachable");
    expect((e as Error).message).toBe("find.json: timed out");
    expect(Date.now() - t0).toBeLessThan(2000);
    const probeHangs = (async (url: string, init?: RequestInit) => {
      if (init?.method === "HEAD") return hang(init);
      return url === `${API}map-finder/1287369/find.json` ? res(JSON.stringify(FIND)) : res("", 404, "text/plain", url);
    }) as unknown as typeof fetch;
    const { src } = await loadFindData("/art/map/", { data: `${API}map-finder/1287369/`, icons: `${API}map-finder-icons/latest/` }, probeHangs, { find: 50, probe: 50 });
    expect(src.icons).toEqual([`${API}map-finder-icons/latest/`, "/art/map/i/"]);
  });

  test("find.json as the panel reads it: missing sections empty, malformed entries left out", () => {
    expect(shapeFind(null)).toBeNull();
    expect(shapeFind([])).toBeNull();
    expect(shapeFind({ error: "x" })).toBeNull();
    const F = shapeFind({ spawns: { a: { n: "A", c: 1 }, b: { n: 3, c: 1 }, c: "x" }, drops: { X: { by: ["a", 4] }, Y: { by: "a" } } })!;
    expect(Object.keys(F.spawns)).toEqual(["a"]);
    // a colour is drawn on the canvas and set as a CSS background: `#hex` only, never a url(…)
    const C = shapeFind({ ore: { a: { n: "A", c: 1, color: "#5fd3c4" }, b: { n: "B", c: 1, color: "url(https://evil.test/x)" }, d: { n: "D", c: 1, color: 7 } } })!;
    expect(C.ore.a.color).toBe("#5fd3c4");
    expect("color" in C.ore.b).toBe(false);
    expect("color" in C.ore.d).toBe(false);
    expect(F.gather).toEqual({});
    expect(F.ore).toEqual({});
    expect(F.chests).toEqual({});
    expect(F.drops).toEqual({ X: { by: ["a"], img: undefined } });
  });
});
