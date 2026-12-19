// SPDX-License-Identifier: MIT
// Kiln's public asset API (https://assets.kiln.nexus): game art for Kiln's admin pages (Kilnwarden panels on any host,
// the Kiln Launcher), served from an R2 bucket by a Cloudflare Worker on the kiln.nexus zone. Read-only and public:
// GET, HEAD and CORS preflights only; no cookies, no sign-in, no HTML.
//
// What exists comes from src/kinds.ts (the kinds and their path rules) and from the bucket (tools/gameart-cdn writes
// it; layout in DESIGN.md):
//   blobs/<sha256>.<ext>               every picture once, by its content (shared by builds and kinds)
//   v1/<kind>/<build>/manifest.json    a build's ids -> blobs (immutable once published)
//   v1/<kind>/builds.json              the published builds and the latest one (written last: publishing a build)
//
// A request: the per-address limit (LIMIT_ALL) -> the route (src/routes.ts) -> the edge cache -> on a miss the
// tighter limit (LIMIT_MISS) and the bucket -> the edge cache keeps the answer. Concrete builds' assets and manifests
// are immutable (a year, `immutable`); "latest" and a build with no pack redirect to the latest build (short-cached);
// the index and the builds list are short-cached. Counts (never addresses) go to Workers Analytics Engine (METRICS).
//
// Tests: `bun test` (test/, an in-memory bucket, cache and limiter). Local run: `bunx wrangler dev` (DESIGN.md).
// The Worker's entry is ./index.ts (its default export only).
import { KINDS, describeKind } from "./kinds";
import { parseRoute, pathAtBuild, type Route } from "./routes";

// ----------------------------------------------------------------------------------------------------- bindings

export interface R2ObjectLike {
  key: string;
  size: number;
  httpEtag: string;
  customMetadata?: Record<string, string>;
}
export interface R2ObjectBodyLike extends R2ObjectLike {
  body: ReadableStream;
  text(): Promise<string>;
}
export interface R2BucketLike {
  get(key: string): Promise<R2ObjectBodyLike | null>;
  head(key: string): Promise<R2ObjectLike | null>;
}
export interface RateLimitLike {
  limit(o: { key: string }): Promise<{ success: boolean }>;
}
export interface AnalyticsLike {
  writeDataPoint(p: { blobs?: string[]; doubles?: number[]; indexes?: string[] }): void;
}
export interface CacheLike {
  match(req: Request): Promise<Response | undefined>;
  put(req: Request, res: Response): Promise<void>;
}
export interface Env {
  BUCKET: R2BucketLike;
  /** every request, per address (generous: a page of icons) */
  LIMIT_ALL?: RateLimitLike;
  /** requests the edge cache could not answer, per address (the bucket's protection) */
  LIMIT_MISS?: RateLimitLike;
  METRICS?: AnalyticsLike;
  /** the deployed version, for /v1/health */
  VERSION?: string;
  /** "1": answer plain http too (wrangler dev); otherwise http is sent to https */
  ALLOW_HTTP?: string;
  /** the limiters' period in seconds (their wrangler.toml `period`): Retry-After */
  LIMIT_PERIOD?: string;
}
export interface Ctx {
  waitUntil(p: Promise<unknown>): void;
}

// --------------------------------------------------------------------------------------------------- documents

export const SERVICE = "kiln-asset-api";
/** Every page under kiln.nexus says this (owner 2026-11-25); the API's index does too. */
export const NOT_NEXUS_MODS = "kiln.nexus is frostdev's own domain for Kiln. It has no affiliation with Nexus Mods (nexusmods.com).";

export interface BuildInfo {
  build: string;
  generated?: string;
  count?: number;
  bytes?: number;
  game?: Record<string, unknown>;
}
export interface BuildsDoc {
  format: 1;
  kind: string;
  latest: string | null;
  builds: BuildInfo[];
}
export interface ManifestFile {
  file: string;
  sha256: string;
  size: number;
  w?: number;
  h?: number;
  type?: string;
}
export interface ManifestEntry extends ManifestFile {
  variants?: Record<string, ManifestFile>;
}
export interface Manifest {
  format: 1;
  kind: string;
  build: string;
  generated: string;
  entries: Record<string, ManifestEntry>;
}

const SHA256 = /^[0-9a-f]{64}$/;

export function blobKey(sha256: string, ext: string): string {
  return `blobs/${sha256}.${ext}`;
}

// ------------------------------------------------------------------------------------- per-isolate memory (memo)

const BUILDS_TTL_MS = 60_000;
// every kind's latest build stays read (five kinds); the bytes kept are capped too, since a kind's manifest may be up to
// its maxManifestBytes (8 MiB) and the parsed copy is a few times its text: eight of the largest would not fit an isolate
const MANIFESTS_KEPT = 8;
const MANIFEST_BYTES_KEPT = 16 << 20;
const HEALTH_TTL_MS = 10_000;
const buildsMemo = new Map<string, { at: number; v: Promise<BuildsDoc | null> }>();
const manifestMemo = new Map<string, Promise<{ text: string; m: Manifest; etag: string } | null>>();
/** the text size of each manifest kept (known once read) */
const manifestBytes = new Map<string, number>();
let healthMemo: { at: number; v: Promise<boolean> } | null = null;

/** Tests: forget what this isolate has read. */
export function resetMemo(): void {
  buildsMemo.clear();
  manifestMemo.clear();
  manifestBytes.clear();
  healthMemo = null;
}

/** Whether the bucket answers: asked at most once per isolate in HEALTH_TTL_MS, so /v1/health (which the edge never
 *  caches) cannot be used to make R2 reads. */
function storageOk(env: Env, now: number): Promise<boolean> {
  if (healthMemo && now - healthMemo.at < HEALTH_TTL_MS) return healthMemo.v;
  const v = env.BUCKET.head("v1/items/builds.json").then(() => true, () => false);
  healthMemo = { at: now, v };
  return v;
}

class BadStore extends Error {}

function loadBuilds(env: Env, kind: string, now: number): Promise<BuildsDoc | null> {
  const hit = buildsMemo.get(kind);
  if (hit && now - hit.at < BUILDS_TTL_MS) return hit.v;
  const v = (async () => {
    const o = await env.BUCKET.get(`v1/${kind}/builds.json`);
    if (!o) return null;
    const d = JSON.parse(await o.text()) as BuildsDoc;
    if (d?.format !== 1 || d.kind !== kind || !Array.isArray(d.builds)) throw new BadStore(`v1/${kind}/builds.json`);
    const spec = KINDS[kind]!;
    d.builds = d.builds.filter((b) => typeof b?.build === "string" && spec.build.test(b.build));
    if (d.latest !== null && !d.builds.some((b) => b.build === d.latest)) d.latest = d.builds.at(-1)?.build ?? null;
    return d;
  })();
  buildsMemo.set(kind, { at: now, v });
  v.catch(() => {
    if (buildsMemo.get(kind)?.v === v) buildsMemo.delete(kind);
  });
  return v;
}

function loadManifest(env: Env, kind: string, build: string): Promise<{ text: string; m: Manifest; etag: string } | null> {
  const key = `v1/${kind}/${build}/manifest.json`;
  const hit = manifestMemo.get(key);
  if (hit) {
    manifestMemo.delete(key);
    manifestMemo.set(key, hit);
    return hit;
  }
  const v = (async () => {
    const o = await env.BUCKET.get(key);
    if (!o) return null;
    if (o.size > KINDS[kind]!.maxManifestBytes) throw new BadStore(`${key}: ${o.size} bytes`);
    const text = await o.text();
    const m = JSON.parse(text) as Manifest;
    if (m?.format !== 1 || m.kind !== kind || m.build !== build || typeof m.entries !== "object" || m.entries === null) throw new BadStore(key);
    const sha = o.customMetadata?.sha256;
    return { text, m, etag: sha && SHA256.test(sha) ? `"${sha}"` : o.httpEtag };
  })();
  manifestMemo.set(key, v);
  // a failure or a manifest not there (yet) is never kept: the next request asks the bucket again
  const forget = () => {
    if (manifestMemo.get(key) === v) { manifestMemo.delete(key); manifestBytes.delete(key); }
  };
  v.then((m) => {
    if (!m) return forget();
    if (manifestMemo.get(key) !== v) return;
    manifestBytes.set(key, m.text.length);
    trimManifests(key);
  }, forget);
  trimManifests(key);
  return v;
}

/** The oldest manifests go while more than MANIFESTS_KEPT or MANIFEST_BYTES_KEPT are kept; `keep` (the one just
 *  asked for) always stays. */
function trimManifests(keep: string): void {
  let bytes = 0;
  for (const n of manifestBytes.values()) bytes += n;
  for (const k of [...manifestMemo.keys()]) {
    if (manifestMemo.size <= MANIFESTS_KEPT && bytes <= MANIFEST_BYTES_KEPT) break;
    if (k === keep) continue;
    manifestMemo.delete(k);
    bytes -= manifestBytes.get(k) ?? 0;
    manifestBytes.delete(k);
  }
}

/** Tests: the manifests this isolate keeps, oldest first. */
export function keptManifests(): string[] {
  return [...manifestMemo.keys()];
}

// ------------------------------------------------------------------------------------------------- responses

const YEAR = "public, max-age=31536000, immutable";
const SHORT = "public, max-age=60";
const FALLBACK = "public, max-age=300";

function baseHeaders(h: Headers): Headers {
  h.set("Access-Control-Allow-Origin", "*");
  h.set("Access-Control-Expose-Headers", "ETag, Kiln-Asset-Build, Kiln-Asset-Fallback, Retry-After");
  h.set("X-Content-Type-Options", "nosniff");
  h.set("Cross-Origin-Resource-Policy", "cross-origin");
  h.set("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'; sandbox");
  h.set("Referrer-Policy", "no-referrer");
  return h;
}

function json(status: number, body: unknown, cache: string, extra?: Record<string, string>): Response {
  const h = baseHeaders(new Headers({ "Content-Type": "application/json; charset=utf-8", "Cache-Control": cache, ...extra }));
  return new Response(JSON.stringify(body, null, 2) + "\n", { status, headers: h });
}

const fail = (status: number, error: string, message: string, cache = SHORT, extra?: Record<string, string>) =>
  json(status, { error, message }, cache, extra);

function redirect(to: string, cache: string, extra?: Record<string, string>): Response {
  const h = baseHeaders(new Headers({ Location: to, "Cache-Control": cache, "Content-Type": "application/json; charset=utf-8", ...extra }));
  return new Response(JSON.stringify({ location: to }) + "\n", { status: 302, headers: h });
}

/** If-None-Match against an ETag (weak comparison, as RFC 9110 asks for GET). */
export function etagMatches(header: string | null, etag: string | null): boolean {
  if (!header || !etag) return false;
  if (header.trim() === "*") return true;
  const bare = (t: string) => t.trim().replace(/^W\//, "");
  return header.split(",").some((t) => bare(t) === bare(etag));
}

function notModified(from: Response): Response {
  const h = new Headers();
  for (const k of ["ETag", "Cache-Control", "Kiln-Asset-Build"]) {
    const v = from.headers.get(k);
    if (v) h.set(k, v);
  }
  return new Response(null, { status: 304, headers: baseHeaders(h) });
}

/** The address a limit counts: an IPv4 address, or an IPv6 address's /64 (one household or server). */
export function limitKey(ip: string | null): string {
  if (!ip) return "unknown";
  if (!ip.includes(":")) return ip;
  const [head, tail] = ip.split("::");
  const a = head ? head.split(":") : [];
  const b = tail !== undefined ? (tail ? tail.split(":") : []) : [];
  const full = tail !== undefined ? [...a, ...Array(Math.max(0, 8 - a.length - b.length)).fill("0"), ...b] : a;
  return full.slice(0, 4).map((g) => g.toLowerCase().replace(/^0+(?=.)/, "")).join(":") + "::/64";
}

// --------------------------------------------------------------------------------------------------- handler

interface Outcome {
  res: Response;
  cache: "hit" | "miss" | "none";
  route: Route;
}

export async function handle(req: Request, env: Env, ctx: Ctx, cache: CacheLike | null): Promise<Response> {
  const started = Date.now();
  let out: Outcome;
  try {
    out = await route(req, env, ctx, cache);
  } catch (e) {
    const bad = e instanceof BadStore;
    out = { res: fail(502, bad ? "bad_store" : "storage", bad ? "The bucket holds something this API cannot read." : "The bucket did not answer.", "no-store"), cache: "none", route: { t: "none", why: "error" } };
  }
  let res = out.res;
  if (req.method === "HEAD") res = new Response(null, { status: res.status, headers: res.headers });
  try {
    const r = out.route;
    env.METRICS?.writeDataPoint({
      blobs: [r.t, "kind" in r ? r.kind : "", "build" in r ? r.build : "", String(res.status), out.cache, String((req as { cf?: { colo?: string } }).cf?.colo ?? "")],
      doubles: [1, Number(res.headers.get("Content-Length") ?? 0), Date.now() - started],
      indexes: ["kind" in r ? r.kind : r.t],
    });
  } catch {
    // metrics never fail a request
  }
  return res;
}

async function route(req: Request, env: Env, ctx: Ctx, cache: CacheLike | null): Promise<Outcome> {
  const url = new URL(req.url);
  const r = parseRoute(url.pathname);
  const plain = (res: Response): Outcome => ({ res, cache: "none", route: r });
  const who = limitKey(req.headers.get("CF-Connecting-IP"));
  const period = env.LIMIT_PERIOD ?? "60";
  const limited = () => plain(fail(429, "rate_limited", `Too many requests from this address. Try again in ${period} s.`, "no-store", { "Retry-After": period }));
  if (env.LIMIT_ALL && !(await env.LIMIT_ALL.limit({ key: who })).success) return limited();
  if (req.method === "OPTIONS") {
    const h = baseHeaders(new Headers({
      "Access-Control-Allow-Methods": "GET, HEAD, OPTIONS",
      "Access-Control-Allow-Headers": "If-None-Match, If-Modified-Since, Cache-Control",
      "Access-Control-Max-Age": "86400",
      "Cache-Control": "public, max-age=86400",
    }));
    return plain(new Response(null, { status: 204, headers: h }));
  }
  if (req.method !== "GET" && req.method !== "HEAD") return plain(fail(405, "method", "GET, HEAD and OPTIONS only.", "no-store", { Allow: "GET, HEAD, OPTIONS" }));
  if (url.protocol === "http:" && env.ALLOW_HTTP !== "1") {
    url.protocol = "https:";
    return plain(redirect(url.toString(), "public, max-age=86400"));
  }
  if (r.t === "none") return plain(fail(404, "not_found", "No such path. See / for what this API serves."));
  if (r.t === "health") {
    if (env.LIMIT_MISS && !(await env.LIMIT_MISS.limit({ key: who })).success) return limited();
    const storage = (await storageOk(env, Date.now())) ? "ok" : "error";
    return plain(json(storage === "ok" ? 200 : 503, { ok: storage === "ok", service: SERVICE, version: env.VERSION ?? "dev", storage, kinds: Object.keys(KINDS) }, "no-store"));
  }

  // everything else is the same for everyone: the edge cache first, by the path alone (a query string never makes a
  // second copy, so it cannot be used to go past the cache)
  const key = new Request(`${url.origin}${url.pathname}`, { method: "GET" });
  const hit = cache ? await cache.match(key) : undefined;
  if (hit) return { res: conditional(req, hit), cache: "hit", route: r };
  if (env.LIMIT_MISS && !(await env.LIMIT_MISS.limit({ key: who })).success) return limited();
  const res = await origin(r, env, url);
  if (cache && res.status !== 429 && res.status < 500) ctx.waitUntil(cache.put(key, res.clone()).catch(() => undefined));
  return { res: conditional(req, res), cache: cache ? "miss" : "none", route: r };
}

function conditional(req: Request, res: Response): Response {
  return res.status === 200 && etagMatches(req.headers.get("If-None-Match"), res.headers.get("ETag")) ? notModified(res) : res;
}

async function origin(r: Route, env: Env, url: URL): Promise<Response> {
  const now = Date.now();
  if (r.t === "index") {
    return json(200, {
      service: SERVICE,
      api: "v1",
      about: "Game art for Kiln's admin pages: Kilnwarden panels and the Kiln Launcher. Public and read-only.",
      notice: NOT_NEXUS_MODS,
      kinds: Object.entries(KINDS).map(([n, k]) => describeKind(n, k)),
      caching: { assets: "immutable at a concrete build", latest: "302 to the latest build", unknownBuild: "302 to the latest build (Kiln-Asset-Fallback: latest)" },
    }, SHORT);
  }
  if (r.t === "builds") {
    const d = await loadBuilds(env, r.kind, now);
    return json(200, { ...describeKind(r.kind, r.spec), latest: d?.latest ?? null, builds: d?.builds ?? [] }, SHORT);
  }
  if (r.t !== "manifest" && r.t !== "asset") return fail(404, "not_found", "No such path.");
  const d = await loadBuilds(env, r.kind, now);
  if (!d?.latest) return fail(404, "not_published", `Nothing is published for ${r.kind} yet.`);
  if (r.build === "latest") return redirect(pathAtBuild(url.pathname, r.kind, d.latest), SHORT, { "Kiln-Asset-Build": d.latest });
  if (!d.builds.some((b) => b.build === r.build)) {
    return redirect(pathAtBuild(url.pathname, r.kind, d.latest), FALLBACK, { "Kiln-Asset-Build": d.latest, "Kiln-Asset-Fallback": "latest" });
  }
  const man = await loadManifest(env, r.kind, r.build);
  if (!man) throw new BadStore(`v1/${r.kind}/${r.build}/manifest.json is listed but missing`);
  if (r.t === "manifest") {
    return new Response(man.text, {
      status: 200,
      headers: baseHeaders(new Headers({ "Content-Type": "application/json; charset=utf-8", "Cache-Control": YEAR, ETag: man.etag, "Kiln-Asset-Build": r.build })),
    });
  }
  const entry = Object.hasOwn(man.m.entries, r.id) ? man.m.entries[r.id]! : null;
  const file = entry && (r.size === null ? entry : entry.variants?.[String(r.size)]);
  if (!file || !SHA256.test(file.sha256) || !file.file.endsWith(`.${r.ext}`)) {
    return fail(404, "no_asset", `No ${r.size === null ? "" : `${r.size} px `}${r.ext} for '${r.id}' in ${r.kind} build ${r.build}.`, SHORT, { "Kiln-Asset-Build": r.build });
  }
  const o = await env.BUCKET.get(blobKey(file.sha256, r.ext));
  if (!o) throw new BadStore(`${blobKey(file.sha256, r.ext)} is in the manifest but missing`);
  return new Response(o.body, {
    status: 200,
    headers: baseHeaders(new Headers({
      "Content-Type": r.spec.formats[r.ext]!,
      "Content-Length": String(o.size),
      "Cache-Control": YEAR,
      ETag: `"${file.sha256}"`,
      "Kiln-Asset-Build": r.build,
    })),
  });
}
