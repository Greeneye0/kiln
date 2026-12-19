// Where the admin map's own art comes from (src/admin/map/artSource.ts, 0.2.0-dev.33.18): the host's own copy always
// first; the hosted copy (AdminHost.mapArtRoot, Kiln's asset API) only where the host makes none itself, pinned to the
// build its redirect lands on, and the build the host asked for kept when the API had another (the page's short line);
// a host that makes its own art is waited for; no cookies or referrer to the API; a probe that hangs gives up, and an
// API that does not answer is "unreachable" (the page's Retry), not "no hosted art".
// The map itself (hosted relief and tiles, the line, local art winning): tests/admin-map-art.spec.ts.
//   bun test unit/admin-map-art.test.ts
import { describe, expect, test } from "bun:test";
import { ART_PROBE, buildOfRoot, findMapArt, hostedInit, mapArtShown, sameArt, setMapArtShown } from "../src/admin/map/artSource";

const API = "https://assets.kiln.nexus/v1/";
const LOCAL = "/assets-local/map/";

/** A response as fetch gives it: `url` is where it ended after redirects; `headers` as the API sends them. */
function res(status: number, type: string, url: string, headers: Record<string, string> = {}): Response {
  const r = new Response(null, { status, headers: { "content-type": type, ...headers } });
  Object.defineProperty(r, "url", { value: url });
  return r;
}

/** A fake fetch answering by URL (absent: 404), keeping every call; `hang`: URLs that never answer until aborted. */
function fakeFetch(answers: Record<string, () => Response>, hang: string[] = []) {
  const calls: { url: string; init?: RequestInit }[] = [];
  const get = (async (url: string, init?: RequestInit) => {
    calls.push({ url, init });
    if (hang.includes(url)) {
      return new Promise<Response>((_, reject) => init?.signal?.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError"))));
    }
    const a = answers[url];
    return a ? a() : res(404, "text/plain", url);
  }) as unknown as typeof fetch;
  return { get, calls };
}

const image = (url: string, headers: Record<string, string> = {}) => () => res(200, "image/webp", url, headers);

describe("the map art's source", () => {
  test("the host's own copy always wins: the hosted art is never asked", async () => {
    const { get, calls } = fakeFetch({ [`${LOCAL}${ART_PROBE}`]: image(`${LOCAL}${ART_PROBE}`) });
    const a = await findMapArt(LOCAL, `${API}map-art/1326332/`, false, get);
    expect(a).toEqual({ root: LOCAL, remote: false, build: null, wanted: null });
    expect(calls.map((c) => c.url)).toEqual([`${LOCAL}${ART_PROBE}`]);
    expect(calls[0]!.init?.method).toBe("HEAD");
  });

  test("a local answer that is not a picture (an SPA's index page) is no art", async () => {
    const { get } = fakeFetch({ [`${LOCAL}${ART_PROBE}`]: () => res(200, "text/html", `${LOCAL}${ART_PROBE}`) });
    expect(await findMapArt(LOCAL, null, false, get)).toBe(false);
  });

  test("no local art and a host that makes none: the hosted art at the build asked, without cookies or referrer", async () => {
    const hosted = `${API}map-art/1326332/`;
    const { get, calls } = fakeFetch({ [`${hosted}${ART_PROBE}`]: image(`${hosted}${ART_PROBE}`, { "Kiln-Asset-Build": "1326332" }) });
    const a = await findMapArt(LOCAL, hosted, false, get);
    expect(a).toEqual({ root: hosted, remote: true, build: "1326332", wanted: null });
    const probe = calls.find((c) => c.url.startsWith(API))!;
    expect(probe.init).toMatchObject({ method: "HEAD", credentials: "omit", referrerPolicy: "no-referrer" });
    expect(probe.init?.signal).toBeDefined();
  });

  test("a build the API has no art for: the build it redirects to is kept, and the build asked is said", async () => {
    const asked = `${API}map-art/1330000/`, landed = `${API}map-art/1326332/`;
    const { get } = fakeFetch({ [`${asked}${ART_PROBE}`]: image(`${landed}${ART_PROBE}`, { "Kiln-Asset-Build": "1326332" }) });
    expect(await findMapArt(LOCAL, asked, false, get)).toEqual({ root: landed, remote: true, build: "1326332", wanted: "1330000" });
  });

  test("`latest`: pinned to the build it lands on, no line (the host named no build)", async () => {
    const asked = `${API}map-art/latest/`, landed = `${API}map-art/1326332/`;
    const { get } = fakeFetch({ [`${asked}${ART_PROBE}`]: image(`${landed}${ART_PROBE}`) });
    expect(await findMapArt(LOCAL, asked, false, get)).toEqual({ root: landed, remote: true, build: "1326332", wanted: null });
  });

  test("a redirect to another site is not followed for the rest: the root asked is kept", async () => {
    const asked = `${API}map-art/latest/`;
    const { get } = fakeFetch({ [`${asked}${ART_PROBE}`]: image(`https://elsewhere.test/v1/map-art/1326332/${ART_PROBE}`, { "Kiln-Asset-Build": "1326332" }) });
    expect(await findMapArt(LOCAL, asked, false, get)).toEqual({ root: asked, remote: true, build: "1326332", wanted: null });
  });

  test("a host that makes its own art (the launcher with the game) is waited for: nothing hosted is asked", async () => {
    const { get, calls } = fakeFetch({});
    expect(await findMapArt(LOCAL, `${API}map-art/latest/`, true, get)).toBe(false);
    expect(calls.map((c) => c.url)).toEqual([`${LOCAL}${ART_PROBE}`]);
  });

  test("no hosted root, an API without the art (404), or an answer that is not a picture: no art (a plain background)", async () => {
    expect(await findMapArt(LOCAL, undefined, false, fakeFetch({}).get)).toBe(false);
    expect(await findMapArt(LOCAL, `${API}map-art/latest/`, false, fakeFetch({}).get)).toBe(false);
    const hosted = `${API}map-art/1326332/`;
    const html = fakeFetch({ [`${hosted}${ART_PROBE}`]: () => res(200, "text/html", `${hosted}${ART_PROBE}`) });
    expect(await findMapArt(LOCAL, hosted, false, html.get)).toBe(false);
  });

  test("offline, a probe that hangs, a server error or a rate limit: unreachable (the page's Retry), never a wait", async () => {
    const offline = (async (url: string) => {
      if (url.startsWith(LOCAL)) return res(404, "text/plain", url);
      throw new TypeError("Failed to fetch");
    }) as unknown as typeof fetch;
    expect(await findMapArt(LOCAL, `${API}map-art/latest/`, false, offline)).toBe("unreachable");
    const hosted = `${API}map-art/1326332/`;
    const t0 = Date.now();
    expect(await findMapArt(LOCAL, hosted, false, fakeFetch({}, [`${hosted}${ART_PROBE}`]).get, 50)).toBe("unreachable");
    expect(Date.now() - t0).toBeLessThan(2000);
    for (const status of [500, 502, 503, 429]) {
      const { get } = fakeFetch({ [`${hosted}${ART_PROBE}`]: () => res(status, "application/json", `${hosted}${ART_PROBE}`) });
      expect([status, await findMapArt(LOCAL, hosted, false, get)]).toEqual([status, "unreachable"]);
    }
    // a host that makes its own art never asks the API, so it is never unreachable either
    expect(await findMapArt(LOCAL, hosted, true, offline)).toBe(false);
  });

  test("the build said by the API is a build number, else the one in the URL", async () => {
    const asked = `${API}map-art/latest/`, landed = `${API}map-art/1326332/`;
    const { get } = fakeFetch({ [`${asked}${ART_PROBE}`]: image(`${landed}${ART_PROBE}`, { "Kiln-Asset-Build": "<b>1</b>" }) });
    expect(await findMapArt(LOCAL, asked, false, get)).toEqual({ root: landed, remote: true, build: "1326332", wanted: null });
  });

  test("hosted files: no cookies, no referrer, a time limit", () => {
    const init = hostedInit(1000);
    expect(init).toMatchObject({ credentials: "omit", referrerPolicy: "no-referrer" });
    expect(init.signal).toBeInstanceOf(AbortSignal);
  });

  test("what the Map page draws, for a host's own notices (useMapArtShown)", () => {
    expect(mapArtShown.getState().src).toBeNull();
    const a = { root: `${API}map-art/1326332/`, remote: true, build: "1326332", wanted: null };
    setMapArtShown(a);
    expect(mapArtShown.getState().src).toEqual(a);
    setMapArtShown(false);
    expect(mapArtShown.getState().src).toBe(false);
    setMapArtShown(null);
    expect(mapArtShown.getState().src).toBeNull();
  });

  test("a root without its last slash is asked as a folder", async () => {
    const hosted = `${API}map-art/1326332`;
    const { get, calls } = fakeFetch({ [`${hosted}/${ART_PROBE}`]: image(`${hosted}/${ART_PROBE}`) });
    expect(await findMapArt(LOCAL, hosted, false, get)).toEqual({ root: `${hosted}/`, remote: true, build: "1326332", wanted: null });
    expect(calls.at(-1)!.url).toBe(`${hosted}/${ART_PROBE}`);
  });

  test("buildOfRoot and sameArt", () => {
    expect(buildOfRoot(`${API}map-art/1326332/`)).toBe("1326332");
    expect(buildOfRoot(`${API}map-art/latest/`)).toBeNull();
    expect(buildOfRoot("/api/core/map-assets/map/")).toBeNull();
    expect(buildOfRoot(null)).toBeNull();
    const a = { root: `${API}map-art/1326332/`, remote: true, build: "1326332", wanted: null };
    expect(sameArt(a, { ...a })).toBe(true);
    expect(sameArt(a, { ...a, wanted: "1330000" })).toBe(false);
    expect(sameArt(a, { ...a, root: LOCAL, remote: false })).toBe(false);
    expect(sameArt(false, false)).toBe(true);
    expect(sameArt(null, false)).toBe(false);
  });
});
