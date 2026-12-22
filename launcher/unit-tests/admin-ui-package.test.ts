// @kiln/admin-ui (launcher/packages/admin-ui, a workspace package built from launcher/src/admin): the launcher's admin
// pages for hosts outside the Tauri app (Kilnwarden). Its entry (src/admin/web.ts) and the WebSocket transport must
// not reach Tauri, the launcher's command layer or its browser mock, neither at run time nor through the types its
// declarations carry.
// Imports are read by parsers, never by a regex over the text: a comment, string, regular expression, template or JSX
// text that says `from "x"` imports nothing.
import { afterAll, describe, expect, test } from "bun:test";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, dirname, join, relative, resolve, sep } from "node:path";
import { parseSync } from "vite";

const LAUNCHER = resolve(import.meta.dir, "..");
const SRC = join(LAUNCHER, "src");
const transpiler = new Bun.Transpiler({ loader: "tsx" });
const EXTS = ["", ".ts", ".tsx", "/index.ts", "/index.tsx"];

/** The string a module-name node holds. Any other shape is a parser change this test has to learn, not a module to skip. */
function moduleName(node: unknown, file: string): string {
  const n = node as { type?: unknown; value?: unknown } | null | undefined;
  if (n?.type === "Literal" && typeof n.value === "string") return n.value;
  throw new Error(`${file}: a module name this test cannot read: ${JSON.stringify(n)?.slice(0, 120)}`);
}

/** Every module a TS/TSX source names: its import and export statements, type-only ones too (`import type`,
 * `import { type T }`, `export type ... from`), `import("m")` of a string, the import type (`import("m").T`,
 * `typeof import("m")`) and `import x = require("m")`. Read from the syntax tree of Vite's parser (oxc, which also
 * builds these sources), so a comment, string, regular expression, template or JSX text that says `from "m"` names
 * nothing. Throws when the source does not parse. */
function sourceSpecifiers(file: string, code: string): string[] {
  // `<T>x` is a type assertion in a .ts file and an element in a .tsx one: the extension picks the grammar
  const { program, errors } = parseSync(file, code, { lang: file.endsWith(".tsx") ? "tsx" : "ts" });
  const error = errors.find((e) => e.severity === "Error");
  if (error) throw new Error(`${file} does not parse: ${error.message}`);
  const specs: string[] = [];
  const visit = (value: unknown): void => {
    if (Array.isArray(value)) return value.forEach(visit);
    if (value === null || typeof value !== "object") return;
    const node = value as Record<string, unknown>;
    switch (node.type) {
      case "ImportDeclaration":
      case "ExportAllDeclaration":
      case "TSImportType":
        specs.push(moduleName(node.source, file));
        break;
      case "ExportNamedDeclaration":
        if (node.source) specs.push(moduleName(node.source, file));
        break;
      case "TSExternalModuleReference":
        specs.push(moduleName(node.expression, file));
        break;
      case "ImportExpression": {
        // import(`./pages/${name}`) names no one module
        const s = node.source as { type?: unknown; value?: unknown } | null;
        if (s?.type === "Literal" && typeof s.value === "string") specs.push(s.value);
      }
    }
    for (const key in node) if (key !== "parent") visit(node[key]);
  };
  visit(program);
  return specs;
}

function resolveRel(from: string, spec: string): string | null {
  for (const e of EXTS) {
    const p = resolve(dirname(from), spec + e);
    if (existsSync(p) && !p.endsWith("/") && (e !== "" || /\.(tsx?|json|css|svg)$/.test(p))) return p;
  }
  return null;
}

/** Every file and bare package `entry` reaches: at run time (`types: false`) or also through type-only imports. */
function graph(entry: string, types: boolean) {
  const files = new Set<string>();
  const bare = new Set<string>();
  const todo = [resolve(entry)];
  while (todo.length) {
    const f = todo.pop()!;
    if (files.has(f)) continue;
    files.add(f);
    if (!/\.tsx?$/.test(f)) continue;
    const code = readFileSync(f, "utf8");
    const specs = transpiler.scanImports(code).map((i) => i.path);
    // Bun's parser leaves out what only types use (`import type`, `import { type T }`, `import("m").T`); the syntax
    // tree keeps it, and nothing a comment or a string says
    if (types) specs.push(...sourceSpecifiers(f, code));
    for (const s of specs) {
      if (s.startsWith(".")) {
        const p = resolveRel(f, s.replace(/\?.*$/, ""));
        if (!p) throw new Error(`${relative(LAUNCHER, f)}: cannot resolve ${s}`);
        todo.push(p);
      } else bare.add(s);
    }
  }
  return { files: [...files].map((f) => relative(LAUNCHER, f).replaceAll(sep, "/")), bare: [...bare] };
}

const LAUNCHER_ONLY = [/^src\/api\/commands\.ts$/, /^src\/api\/mock/, /^src\/api\/adminTauri\.ts$/, /^src\/api\/fallback\.ts$/, /^src\/components\//, /^src\/ui\/(TaskProgress|DropZone|dialogFolder)\./, /^src\/pages\//, /^src\/shell\/(?!serverNav\.ts$)/, /^src\/admin\/mock\//];

describe("@kiln/admin-ui", () => {
  test("is a workspace package with an entry, its types and its styles", () => {
    const pkg = JSON.parse(readFileSync(join(LAUNCHER, "packages", "admin-ui", "package.json"), "utf8"));
    expect(pkg.name).toBe("@kiln/admin-ui");
    expect(pkg.private).toBe(true);
    expect(pkg.exports["."]).toEqual({ types: "./dist/types/admin/web.d.ts", import: "./dist/admin-ui.js" });
    expect(pkg.exports["./style.css"]).toBe("./dist/admin-ui.css");
    for (const p of ["react", "react-dom", "react-router-dom", "@tanstack/react-query"]) expect(pkg.peerDependencies[p]).toBeString();
    const launcher = JSON.parse(readFileSync(join(LAUNCHER, "package.json"), "utf8"));
    expect(launcher.workspaces).toContain("packages/admin-ui");
    expect(launcher.scripts["build:admin-ui"]).toBeString();
  });

  test("src/admin itself has no package.json: the launcher's import(\"./admin\") stays src/admin/index.tsx", () => {
    // a package.json there would make bundlers resolve the folder through its exports (the built bundle, with a hub of
    // its own that the launcher never configured)
    expect(existsSync(join(SRC, "admin", "package.json"))).toBe(false);
    expect(readFileSync(join(SRC, "App.tsx"), "utf8")).toContain('import("./admin")');
  });

  for (const types of [false, true]) {
    test(`the entry reaches no Tauri, command layer or mock ${types ? "through its types" : "at run time"}`, () => {
      const g = graph(join(SRC, "admin", "web.ts"), types);
      expect(g.bare.filter((b) => b.startsWith("@tauri-apps/"))).toEqual([]);
      expect(g.files.filter((f) => LAUNCHER_ONLY.some((r) => r.test(f)))).toEqual([]);
      // what it is made of: the admin pages, the hub, the WebSocket transport, the design system, the texts
      for (const f of ["src/admin/index.tsx", "src/api/admin.ts", "src/api/adminWs.ts", "src/ui/Modal.tsx", "src/i18n/index.ts"]) expect(g.files).toContain(f);
      // the look editor's 3D character stays in the launcher (owner decision 5 of dev33 char3d: Kilnwarden draws no 3D)
      expect(g.bare.filter((b) => b === "three" || b.startsWith("three/"))).toEqual([]);
      expect(g.files.filter((f) => /^src\/editor\/kiln\/(char3d\/|LookViewport)/.test(f))).toEqual([]);
    });
  }

  test("the entry writes no inline style or script into HTML (Kiln Web Admin's CSP: style-src 'self', script-src 'self')", () => {
    // what a strict CSP refuses: a style attribute in HTML a module writes (a Leaflet divIcon's or tooltip's html, an
    // innerHTML) or sets as an attribute, a <style> element, raw HTML from React, eval. Allowed and used: React's
    // style={{...}} and element.style (the CSSOM). tests/admin-ui-csp.spec.ts runs the pages under the real header.
    const RULES: [RegExp, string][] = [
      [/\sstyle\s*=\s*(?:\\?["'`]|\$\{)/, "a style attribute in an HTML string"],
      [/setAttribute(?:NS)?\(\s*(?:null\s*,\s*)?["'`]style["'`]/, "setAttribute(\"style\")"],
      [/<style[\s>]|createElement\(\s*["'`]style["'`]/, "a <style> element"],
      [/dangerouslySetInnerHTML|insertAdjacentHTML/, "raw HTML"],
      [/\beval\(|new Function\(/, "eval"],
    ];
    const found: string[] = [];
    for (const f of graph(join(SRC, "admin", "web.ts"), false).files.filter((f) => /\.tsx?$/.test(f))) {
      readFileSync(join(LAUNCHER, f), "utf8").split("\n").forEach((line, i) => {
        if (/^\s*(\/\/|\*|\/\*)/.test(line)) return;
        for (const [re, what] of RULES) if (re.test(line)) found.push(`${f}:${i + 1}: ${what}`);
      });
    }
    expect(found).toEqual([]);
  });

  test("the WebSocket transport alone reaches nothing of the launcher's backend", () => {
    const g = graph(join(SRC, "api", "adminWs.ts"), true);
    expect(g.bare.filter((b) => b.startsWith("@tauri-apps/"))).toEqual([]);
    expect(g.files.filter((f) => /^src\/api\/(commands|adminTauri|mock)/.test(f))).toEqual([]);
  });

  test("the launcher installs the Tauri transport before anything renders", () => {
    const main = readFileSync(join(SRC, "main.tsx"), "utf8");
    expect(main).toMatch(/^import "\.\/api\/adminTauri";/m);
    // the launcher's own transport is where Tauri is
    const own = transpiler.scanImports(readFileSync(join(SRC, "api", "adminTauri.ts"), "utf8")).map((i) => i.path);
    expect(own).toContain("@tauri-apps/api/core");
    expect(own).toContain("./commands");
  });
});

// What graph(..., true) reads from a source's types. Each comment, string, regular expression, template and JSX text in
// ENTRY says `from "./decoy-..."` or `import("./decoy-...").X`, and each decoy exists, so a scanner that took one for an
// import would reach it. The old regexes over the text, `^\s*(import|export)\s+type\s[^;]*?from "m"` (lazy across lines)
// and `import("m").X`, reached every decoy: the 32.17 shape (an `export type` body whose comment says `from "..."`), a
// block comment or template or JSX text line that starts `import type`, `import("...").X` in a line comment, a string, a
// JSX attribute or a regular expression. They also missed real type imports: `import { type B }`, `typeof import("m")`
// and an `import type` after a regular expression or JSX on the same line (not at the start of its line). The .d.ts
// tokenizer (scripts/module-specifiers.ts) cannot read these sources either: it takes the `'` in `/'/` or in JSX text
// (`it's`) for a string that runs to the end of the line, and `//` in JSX text for a comment, hiding what follows.
const ENTRY = [
  'import type { A } from "./a";',
  'import { type B } from "./b";',
  'import { C, type CT } from "./c";',
  'import type * as NS from "./ns";',
  'export type { E } from "./e";',
  'export type * from "./star";',
  'import type { InvokeArgs } from "@tauri-apps/api/core";',
  '// the old shape was import("./decoy-line").Shape',
  "/*",
  'import type { Old } from "./decoy-block";',
  "*/",
  "export type Step = {",
  '  /** where a step from "./decoy-jsdoc" lands; default the lower end, else 0 */',
  "  start: number;",
  "};",
  "export type Pattern = RegExp",
  'const decoyRx = /import("decoy-regex").x/',
  "const help = `",
  'export type { T } from "./decoy-template";',
  "`;",
  "const said = 'import(\"./decoy-string\").S';",
  'export type Q = typeof import("./query");',
  'export type U = import("./qualified").U<A>;',
  'const apostrophe = /\'/; import type { AfterRegex } from "./after-regex";',
  'export const Note = () => <p>// it\'s fine</p>; import type { AfterJsx } from "./after-jsx";',
  "export function Help(): unknown {",
  '  const half = C / 2; // import("./decoy-division").X',
  "  return (",
  '    <pre title=\'import("./decoy-attr").A\'>',
  '      import type Jsx from "./decoy-jsx";',
  "    </pre>",
  "  );",
  "}",
  "export const all = [decoyRx, help, said, apostrophe, half];",
  "",
].join("\n");
const REAL = ["a.ts", "b.ts", "c.ts", "ns.ts", "e.ts", "star.ts", "query.ts", "qualified.ts", "after-regex.ts", "after-jsx.ts"];
const DECOYS = ["decoy-line.ts", "decoy-block.ts", "decoy-jsdoc.ts", "decoy-template.ts", "decoy-string.ts", "decoy-division.ts", "decoy-attr.ts", "decoy-jsx.ts"];

describe("imports are read from the syntax tree, not the text", () => {
  const dir = mkdtempSync(join(tmpdir(), "admin-ui-imports-"));
  afterAll(() => rmSync(dir, { recursive: true, force: true }));
  writeFileSync(join(dir, "entry.tsx"), ENTRY);
  for (const f of [...REAL, ...DECOYS]) writeFileSync(join(dir, f), f === "c.ts" ? "export const C = 4;\nexport type CT = 1;\n" : `export type U<T = 1> = T;\n`);
  const reached = (types: boolean) => {
    const g = graph(join(dir, "entry.tsx"), types);
    return { files: g.files.map((f) => basename(f)).sort(), bare: g.bare };
  };

  test("sourceSpecifiers: every real import, type-only ones too, in order; nothing a comment, string, regex, template or JSX text says", () => {
    expect(sourceSpecifiers("entry.tsx", ENTRY)).toEqual(["./a", "./b", "./c", "./ns", "./e", "./star", "@tauri-apps/api/core", "./query", "./qualified", "./after-regex", "./after-jsx"]);
    // a .ts file is read as TypeScript, where `<unknown>G` is a type assertion; dynamic imports of a string count
    const legacy = 'import G = require("./g");\nimport type L = require("./l");\nexport const v = <unknown>G, lazy = () => import("./dyn"), pick = (n: string) => import(`./pages/${n}`);\n';
    expect(sourceSpecifiers("legacy.ts", legacy)).toEqual(["./g", "./l", "./dyn"]);
    // a source that does not parse fails the test instead of passing unchecked
    expect(() => sourceSpecifiers("broken.tsx", 'import type { A } from "unterminated\n')).toThrow("broken.tsx does not parse");
  });

  test("through its types, graph reaches every real import and no decoy (the old regexes reached all 8 decoys and missed 4 real ones)", () => {
    const g = reached(true);
    expect(g.files).toEqual(["entry.tsx", ...REAL].sort());
    for (const d of DECOYS) expect(g.files).not.toContain(d);
    // a package that only types import still counts (how the entry's types would bring Tauri in); one a regex names does not
    expect(g.bare).toContain("@tauri-apps/api/core");
    expect(g.bare).not.toContain("decoy-regex");
  });

  test("at run time, graph reaches only the value import", () => {
    const g = reached(false);
    expect(g.files).toEqual(["c.ts", "entry.tsx"]);
    expect(g.bare).not.toContain("@tauri-apps/api/core");
  });
});
