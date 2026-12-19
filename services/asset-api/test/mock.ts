// SPDX-License-Identifier: MIT
// In-memory stand-ins for the Worker's bindings: an R2 bucket (get/head, counted), the edge cache (by URL, honouring
// max-age), a rate limiter (a fixed count per key) and Analytics Engine (the data points, kept).
import { createHash } from "node:crypto";
import type { AnalyticsLike, CacheLike, Ctx, Env, R2BucketLike, R2ObjectBodyLike, R2ObjectLike, RateLimitLike } from "../src/api";

export class MemBucket implements R2BucketLike {
  objects = new Map<string, { data: Uint8Array<ArrayBuffer>; meta?: Record<string, string> }>();
  gets = 0;
  heads = 0;
  fail = false;

  put(key: string, data: string | Uint8Array<ArrayBuffer>, meta?: Record<string, string>) {
    this.objects.set(key, { data: typeof data === "string" ? new TextEncoder().encode(data) : data, meta });
  }

  private obj(key: string): R2ObjectLike | null {
    const o = this.objects.get(key);
    if (!o) return null;
    const md5 = createHash("md5").update(o.data).digest("hex");
    return { key, size: o.data.byteLength, httpEtag: `"${md5}"`, customMetadata: o.meta };
  }

  async head(key: string) {
    this.heads++;
    if (this.fail) throw new Error("r2 down");
    return this.obj(key);
  }

  async get(key: string): Promise<R2ObjectBodyLike | null> {
    this.gets++;
    if (this.fail) throw new Error("r2 down");
    const base = this.obj(key);
    if (!base) return null;
    const data = this.objects.get(key)!.data;
    return { ...base, body: new Response(data).body!, text: async () => new TextDecoder().decode(data) };
  }
}

export class MemCache implements CacheLike {
  entries = new Map<string, { res: Response; until: number }>();
  now = () => Date.now();

  async match(req: Request) {
    const e = this.entries.get(req.url);
    if (!e || e.until < this.now()) return undefined;
    return e.res.clone();
  }

  async put(req: Request, res: Response) {
    const cc = res.headers.get("Cache-Control") ?? "";
    const age = /max-age=(\d+)/.exec(cc);
    if (!age || /no-store|private/.test(cc)) return;
    this.entries.set(req.url, { res: new Response(await res.arrayBuffer(), res), until: this.now() + Number(age[1]) * 1000 });
  }
}

export class Limiter implements RateLimitLike {
  counts = new Map<string, number>();
  constructor(public max: number) {}
  async limit({ key }: { key: string }) {
    const n = (this.counts.get(key) ?? 0) + 1;
    this.counts.set(key, n);
    return { success: n <= this.max };
  }
}

export class Points implements AnalyticsLike {
  points: { blobs?: string[]; doubles?: number[]; indexes?: string[] }[] = [];
  writeDataPoint(p: { blobs?: string[]; doubles?: number[]; indexes?: string[] }) {
    this.points.push(p);
  }
}

export class WaitCtx implements Ctx {
  pending: Promise<unknown>[] = [];
  waitUntil(p: Promise<unknown>) {
    this.pending.push(p);
  }
  async settle() {
    await Promise.all(this.pending.splice(0));
  }
}

export const sha256 = (b: string | Uint8Array) => createHash("sha256").update(b).digest("hex");

/** A published build: blobs, the manifest, builds.json (latest = the last build given). */
export function publish(
  b: MemBucket,
  kind: string,
  builds: { build: string; entries: Record<string, { data: string | Uint8Array<ArrayBuffer>; ext?: string; variants?: Record<string, string | Uint8Array<ArrayBuffer>> }> }[],
) {
  const bytes = (d: string | Uint8Array<ArrayBuffer>) => (typeof d === "string" ? new TextEncoder().encode(d) : d);
  for (const { build, entries } of builds) {
    const m: Record<string, unknown> = {};
    for (const [id, e] of Object.entries(entries)) {
      const ext = e.ext ?? "webp";
      const raw = bytes(e.data);
      const h = sha256(raw);
      b.put(`blobs/${h}.${ext}`, raw, { sha256: h });
      const variants: Record<string, unknown> = {};
      for (const [size, data] of Object.entries(e.variants ?? {})) {
        const vraw = bytes(data);
        const vh = sha256(vraw);
        b.put(`blobs/${vh}.${ext}`, vraw, { sha256: vh });
        variants[size] = { file: `${id}@${size}.${ext}`, sha256: vh, size: vraw.byteLength };
      }
      m[id] = { file: `${id}.${ext}`, sha256: h, size: raw.byteLength, ...(e.variants ? { variants } : {}) };
    }
    const text = JSON.stringify({ format: 1, kind, build, generated: "2026-11-29T00:00:00Z", entries: m });
    b.put(`v1/${kind}/${build}/manifest.json`, text, { sha256: sha256(text) });
  }
  b.put(`v1/${kind}/builds.json`, JSON.stringify({ format: 1, kind, latest: builds.at(-1)!.build, builds: builds.map((x) => ({ build: x.build })) }));
}

export function env(bucket: MemBucket, extra: Partial<Env> = {}): Env {
  return { BUCKET: bucket, ALLOW_HTTP: "1", VERSION: "test", ...extra };
}
