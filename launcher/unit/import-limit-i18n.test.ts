import { afterEach, beforeEach, expect, test } from "bun:test";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { registerLocale, resetLocalesForTests, setLanguage } from "../src/i18n";
import { flatten, placeholders } from "../src/i18n/format";
import { errorText } from "../src/ui/format";

const LOCALES = ["de", "en", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "zh-CN"] as const;

const REQUIRED_KEYS = [
  "errors.diskSpace",
  "errors.importLimit.dll",
  "errors.importLimit.modSize",
  "errors.importLimit.zipSize",
  "errors.importLimit.zipEntries",
  "errors.importLimit.zipMismatch",
  "errors.importLimit.memoryFile",
  "errors.importLimit.zipPassword",
  "errors.importLimit.zipPaths",
  "errors.importLimit.sevenzSize",
  "errors.importLimit.sevenzMismatch",
  "errors.importLimit.rarTimeout",
  "errors.importLimit.rarSize",
  "errors.importLimit.nexusDownload",
  "errors.importLimit.nexusUnpacked",
  "errors.importLimit.linkSize",
] as const;

function loadLocale(tag: string): Record<string, string> {
  const raw = JSON.parse(readFileSync(join(import.meta.dir, "..", "src", "i18n", `${tag}.json`), "utf8"));
  return flatten(raw);
}

beforeEach(() => {
  resetLocalesForTests();
  setLanguage("en");
});

afterEach(() => {
  resetLocalesForTests();
  setLanguage("en");
});

test("every shipped locale translates import limit and disk space errors with matching placeholders", () => {
  const en = loadLocale("en");
  for (const tag of LOCALES) {
    const table = loadLocale(tag);
    for (const key of REQUIRED_KEYS) {
      expect(table[key], `${tag}:${key}`).toBeDefined();
      expect(table[key].trim().length, `${tag}:${key}`).toBeGreaterThan(0);
      expect(placeholders(table[key]).sort(), `${tag}:${key}`).toEqual(placeholders(en[key]).sort());
      if (tag !== "en") {
        expect(table[key], `${tag}:${key} must be translated`).not.toBe(en[key]);
      }
    }
  }
});

test("errorText translates structured disk space and import limit refusals in the active language", () => {
  const de = JSON.parse(readFileSync(join(import.meta.dir, "..", "src", "i18n", "de.json"), "utf8"));
  registerLocale("de", de);

  const diskErr = {
    code: "io",
    message: "raw backend fallback",
    detail: { neededBytes: 2 * 1024 * 1024 * 1024, freeBytes: 512 * 1024 * 1024 },
  };
  expect(errorText(diskErr)).toBe("Not enough free disk space: 2.0 GB needed, 512 MB free. Free some space and try again.");

  setLanguage("de");
  expect(errorText(diskErr)).toContain("Nicht genug freier Speicherplatz");
  expect(errorText(diskErr)).toContain("2.0 GB");
  expect(errorText(diskErr)).toContain("512 MB");

  expect(errorText({ code: "refused", message: "raw", detail: { importLimit: "modSize" } })).toContain("64 GiB");
  expect(errorText({ code: "refused", message: "raw", detail: { importLimit: "modSize" } })).toContain("Die Mod");
  expect(errorText({ code: "refused", message: "raw", detail: { importLimit: "dll" } })).toContain("512 MiB");
  expect(errorText({ code: "refused", message: "raw", detail: { importLimit: "linkSize", limitGiB: 64, host: "example.org" } }))
    .toContain("example.org");

  // ImportReport.skipped has only a reason string, including for a mixed drop.
  expect(errorText({ code: "refused", message: loadLocale("en")["errors.importLimit.dll"] })).toBe(loadLocale("de")["errors.importLimit.dll"]);
  expect(errorText({ code: "io", message: "Kiln needs 5.0 GB of free disk space, but only 0 B is free." }))
    .toContain("Nicht genug freier Speicherplatz");

  expect(errorText({ code: "refused", message: "This archive would unpack to more than 8192 MiB, the limit for a download of this size." }))
    .toBe(loadLocale("de")["errors.importLimit.nexusUnpacked"].replace("{limit}", "8192"));
  expect(errorText({ code: "refused", message: "raw", detail: { importLimit: "nexusDownload", limitGiB: 128 } }))
    .toContain("128 GiB");

  // Unknown detail falls back cleanly to backend message.
  expect(errorText({ code: "refused", message: "Something else", detail: { importLimit: "unknownKind" } }))
    .toBe("Something else");
});

test("every import refusal selects the right localized limit", () => {
  for (const tag of LOCALES) {
    const table = loadLocale(tag);
    if (tag !== "en") registerLocale(tag, JSON.parse(readFileSync(join(import.meta.dir, "..", "src", "i18n", tag + ".json"), "utf8")));
    setLanguage(tag);
    for (const key of REQUIRED_KEYS.slice(1)) {
      const kind = key.split(".").pop()!;
      const download = kind === "nexusDownload" || kind === "linkSize";
      const msg = errorText({ code: "refused", message: "raw", detail: { importLimit: kind, host: "example.org", limitGiB: 64, limitMiB: 8192 } });
      expect(msg).toBe(table[key].replace("{host}", "example.org").replace("{limit}", download ? "64" : "8192"));
      if (kind === "modSize") {
        expect(msg).toMatch(/64\s*GiB/);
        expect(msg).toMatch(/128\s*GiB/);
      }
      if (download) expect(msg).toMatch(/64\s*GiB/);
      if (["zipSize", "sevenzSize", "rarSize", "nexusUnpacked"].includes(kind)) expect(msg).toMatch(/8192\s*MiB/);
      if (kind === "dll" || kind === "memoryFile") expect(msg).toMatch(/512\s*MiB/);
      if (kind === "zipPaths") expect(msg).toContain("32");
    }
  }
});
