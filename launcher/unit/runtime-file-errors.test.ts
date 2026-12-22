// What the backend says in parts about the runtime's file (kiln_manage bundle::SAID, detail.runtimeFile) is said in every
// language the launcher has, with the names and sizes in it; anything else keeps the backend's own message.
import { afterAll, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import { errorText, fmtBytes, inWords } from "../src/ui/format";

const I18N = join(import.meta.dir, "../src/i18n");

const SAID = {
  offline: { kiln: "1.2.3" },
  stopped: { kiln: "1.2.3" },
  unavailable: { kiln: "1.2.3", file: "kiln-runtime-1.2.3.zip" },
  full: { kiln: "1.2.3", free: 50 << 20, need: 200 << 20 },
  unwritable: { folder: "/data/kiln/runtime" },
  gone: { folder: "/data/kiln/runtime" },
  inTheWay: { path: "/data/kiln/runtime/.download" },
  wrongFile: { name: "my.zip", kiln: "1.2.3", file: "kiln-runtime-1.2.3.zip", url: "https://example.org/kiln-runtime-1.2.3.zip" },
  changed: { kiln: "1.2.3" },
};
const error = (why: string, parts: object) => ({ code: "network" as const, message: "backend words", detail: { system: "os words", runtimeFile: { why, ...parts } } });

afterAll(() => { resetLocalesForTests(); setLanguage("en"); });

test("every reason is said in every language, with its names and sizes", () => {
  const english: Record<string, string> = {};
  const others = readdirSync(I18N).filter((f) => f.endsWith(".json") && f !== "en.json").map((f) => f.slice(0, -".json".length));
  expect(others.length).toBeGreaterThanOrEqual(10);
  for (const tag of ["en", ...others]) {
    if (tag !== "en") registerLocale(tag, JSON.parse(readFileSync(join(I18N, `${tag}.json`), "utf8")));
    setLanguage(tag);
    for (const [why, parts] of Object.entries(SAID)) {
      const text = errorText(error(why, parts));
      expect(text, `${tag} ${why}`).not.toContain("backend words");
      expect(text, `${tag} ${why}`).not.toMatch(/[{}]|runtime\.download/);
      for (const v of Object.values(parts)) expect(text, `${tag} ${why}`).toContain(typeof v === "number" ? fmtBytes(v) : v);
      if (tag === "en") english[why] = text;
      else expect(text, `${tag} ${why}`).not.toBe(english[why]);
    }
  }
});

test("a reason this launcher does not know, and any other error, keep the backend's message", () => {
  expect(inWords(error("somethingNew", {})).message).toBe("backend words");
  for (const detail of [undefined, null, "text", [], { runtimeFile: "text" }, { runtimeFile: null }]) {
    expect(inWords({ code: "io", message: "backend words", detail } as never).message).toBe("backend words");
  }
});
