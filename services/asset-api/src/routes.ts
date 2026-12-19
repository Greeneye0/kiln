// SPDX-License-Identifier: MIT
// A request path as what it asks for. Pure (no bucket, no cache), for the unit tests. Anything that is not exactly one
// of these shapes is "none" (a 404 that never reaches the bucket).
//
//   /                                      the index (also /v1 and /v1/)
//   /v1/health                             liveness and the bucket's answer
//   /v1/<kind>                             the kind's published builds and the latest one
//   /v1/<kind>/<build>/manifest.json       one build's manifest
//   /v1/<kind>/<build>/<id>.<ext>          one asset at its full size
//   /v1/<kind>/<build>/<id>@<size>.<ext>   a smaller variant
//   /v1/<kind>/<build>/<alias>             a kind's alias of an asset (items: icons/<id>_icon.webp)
//   /v1/<kind>/<build>/<path>.<ext>        a `paths` kind's asset (map-art: gpu/d/3_4.webp, game/lang/de-DE.json)
// <build> is a build of the kind's shape, or "latest".
import { KINDS, type KindSpec } from "./kinds";

export type Route =
  | { t: "index" }
  | { t: "health" }
  | { t: "builds"; kind: string; spec: KindSpec }
  | { t: "manifest"; kind: string; spec: KindSpec; build: string }
  | { t: "asset"; kind: string; spec: KindSpec; build: string; id: string; size: number | null; ext: string }
  | { t: "none"; why: string };

const none = (why: string): Route => ({ t: "none", why });

/** The part of a path after `/v1/<kind>/<build>/`, as an asset of the kind (or null). */
export function parseAsset(spec: KindSpec, rest: string): { id: string; size: number | null; ext: string } | null {
  for (const a of spec.aliases ?? []) {
    const m = a.pattern.exec(rest);
    if (m && spec.id.test(m[a.idGroup]!) && spec.formats[a.ext]) return { id: m[a.idGroup]!, size: null, ext: a.ext };
  }
  // a `paths` kind's id may hold `/`: its pattern names every segment (parseRoute has already refused empty, `.` and
  // `..` segments and `%`)
  if (rest.includes("/") && !spec.paths) return null;
  const dot = rest.lastIndexOf(".");
  if (rest.lastIndexOf("/") > dot) return null;
  if (dot <= 0) return null;
  const ext = rest.slice(dot + 1);
  if (!Object.hasOwn(spec.formats, ext)) return null;
  let id = rest.slice(0, dot);
  let size: number | null = null;
  const at = id.lastIndexOf("@");
  if (at >= 0) {
    const s = id.slice(at + 1);
    if (!/^[1-9][0-9]{0,4}$/.test(s)) return null;
    size = Number(s);
    id = id.slice(0, at);
    // the full size has no suffix of its own: one URL per picture
    if (!spec.sizes.includes(size) || size === spec.sizes[0]) return null;
  }
  if (!spec.id.test(id) || (spec.formatOf && spec.formatOf(id) !== ext)) return null;
  return { id, size, ext };
}

export function parseRoute(pathname: string): Route {
  if (pathname === "/" || pathname === "/v1" || pathname === "/v1/") return { t: "index" };
  // no percent-escapes, no empty or dot segments: every valid path is already in its one canonical form
  if (pathname.includes("%") || pathname.includes("//") || /\/\.\.?(\/|$)/.test(pathname)) return none("not a canonical path");
  if (!pathname.startsWith("/v1/")) return none("not under /v1/");
  const parts = pathname.slice(4).split("/");
  if (parts.length === 1 && parts[0] === "health") return { t: "health" };
  const kind = parts[0]!;
  if (!Object.hasOwn(KINDS, kind)) return none("no such kind");
  const spec = KINDS[kind]!;
  if (parts.length === 1) return { t: "builds", kind, spec };
  const build = parts[1]!;
  if (build !== "latest" && !spec.build.test(build)) return none("not a build");
  if (parts.length < 3) return none("no asset");
  const rest = parts.slice(2).join("/");
  if (rest === "manifest.json") return { t: "manifest", kind, spec, build };
  const a = parseAsset(spec, rest);
  return a ? { t: "asset", kind, spec, build, ...a } : none("not an asset of this kind");
}

/** The same request at another build (the redirect of "latest" and of a build with no pack). */
export function pathAtBuild(pathname: string, kind: string, build: string): string {
  const head = `/v1/${kind}/`;
  const after = pathname.slice(head.length);
  return head + build + after.slice(after.indexOf("/"));
}
