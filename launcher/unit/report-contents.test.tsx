import { expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { renderToStaticMarkup } from "react-dom/server";
import "../src/i18n/index";
import { registerLocale, setLanguage, t } from "../src/i18n";
import { mockReportContents } from "../src/api/mockReport";
import { ReportContentsBody, ReportContentsFooter, aboutText, previewWithTimeout, toggled } from "../src/components/ReportContents";

const noop = () => {};

test("the optional ShroudForge file explains exactly which log lines go to support", () => {
  const c = mockReportContents([]);
  const path = "game/shroudforge/logs/shroudforge-client.log";
  const file = { path, group: "mods" as const, about: "shroudforge-log", size: 64, excludable: true, excluded: false, replaced: {} };
  c.files.push(file);
  const description = "Startup lines from the ShroudForge client log";
  expect(aboutText(file)).toBe(description);
  const html = renderToStaticMarkup(
    <ReportContentsBody contents={c} error={null} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />,
  );
  expect(html).toContain(description);
  expect(html).toContain(path);
  expect(toggled([], c, path)).toEqual([path]);
  expect(toggled([], c, null)).toContain(path);
  expect(aboutText({ ...file, about: "unknown-log" })).toBe(t("reportContents.about.mod-log"));

  const dir = join(import.meta.dir, "..", "src", "i18n");
  for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
    const data = JSON.parse(readFileSync(join(dir, name), "utf8"));
    expect(data.reportContents.about["shroudforge-log"], name).toContain("ShroudForge");
  }
});

test("the log of the session before has its own plain name in every language and always stays in", () => {
  const c = mockReportContents([]);
  const path = "game/kiln/logs/kiln.prev.log";
  const file = { path, group: "kiln" as const, about: "kiln-prev-log", size: 64, excludable: false, excluded: false, replaced: {} };
  c.files.push(file);
  expect(aboutText(file)).toBe("Kiln's log of the session before");
  const html = renderToStaticMarkup(
    <ReportContentsBody contents={c} error={null} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />,
  );
  expect(html).toContain(path);
  expect(toggled([], c, null)).not.toContain(path);
  const dir = join(import.meta.dir, "..", "src", "i18n");
  for (const name of readdirSync(dir).filter((n) => n.endsWith(".json"))) {
    const about = JSON.parse(readFileSync(join(dir, name), "utf8")).reportContents.about;
    expect(about["kiln-prev-log"], name).toContain("Kiln");
    expect(about["kiln-prev-log"], name).not.toBe(about["kiln-log"]);
  }
});

test("previewWithTimeout rejects with a clear error if report_preview hangs", async () => {
  const stalled = () => new Promise<string>(() => {});
  await expect(previewWithTimeout(stalled, 20, "Report preview timed out while checking the game folder."))
    .rejects.toThrow("Report preview timed out while checking the game folder.");
});

test("previewWithTimeout resolves normally when report_preview completes in time", async () => {
  await expect(previewWithTimeout(async () => "ok", 1000)).resolves.toBe("ok");
});

test("previewWithTimeout rejects immediately when AbortSignal aborts and clears timer", async () => {
  const controller = new AbortController();
  const stalled = () => new Promise<string>(() => {});
  const p = previewWithTimeout(stalled, 300, "timed out", controller.signal);
  controller.abort();
  await expect(p).rejects.toThrow(/abort/i);
});

const saveButtonTag = (html: string) => html.match(/<button[^>]*data-testid="krc-save"[^>]*>/)?.[0] ?? "";

test("ReportContents shows loading feedback while waiting, then enables Save and Retry on error/timeout", () => {
  const loadingHtml = renderToStaticMarkup(
    <>
      <ReportContentsBody contents={undefined} error={null} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />
      <ReportContentsFooter contents={undefined} error={null} onClose={noop} onSave={noop} />
    </>,
  );
  expect(loadingHtml).toContain(t("reportContents.loading"));
  expect(saveButtonTag(loadingHtml)).toContain("disabled");

  const err = new Error(t("reportContents.timedOut"));
  const failedHtml = renderToStaticMarkup(
    <>
      <ReportContentsBody contents={undefined} error={err} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />
      <ReportContentsFooter contents={undefined} error={err} onClose={noop} onSave={noop} />
    </>,
  );
  expect(failedHtml).toContain(t("reportContents.failed"));
  expect(failedHtml).toContain(t("reportContents.timedOut"));
  expect(failedHtml).toContain(t("common.retry"));
  expect(saveButtonTag(failedHtml)).not.toContain("disabled");

  const c = mockReportContents([]);
  const readyHtml = renderToStaticMarkup(
    <>
      <ReportContentsBody contents={c} error={null} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />
      <ReportContentsFooter contents={c} error={null} onClose={noop} onSave={noop} />
    </>,
  );
  expect(readyHtml).toContain("game/kiln/logs/kiln.log");
  expect(saveButtonTag(readyHtml)).not.toContain("disabled");
});

test("ReportContentsBody localizes backend ErrorCode::Timeout errors", () => {
  const de = JSON.parse(readFileSync(join(import.meta.dir, "..", "src", "i18n", "de.json"), "utf8"));
  registerLocale("de", de);
  setLanguage("de");
  try {
    const backendTimeout = { code: "timeout", message: "Building the report preview timed out while reading game or launcher files." };
    const html = renderToStaticMarkup(
      <ReportContentsBody contents={undefined} error={backendTimeout} exclude={[]} onExclude={noop} onView={noop} onRetry={noop} />,
    );
    expect(html).toContain(t("reportContents.timedOut"));
    expect(html).not.toContain("Building the report preview timed out");
  } finally {
    setLanguage("en");
  }
});

test("all 11 shipped locales translate reportContents.loading and reportContents.timedOut without em dashes", () => {
  const dir = join(import.meta.dir, "..", "src", "i18n");
  const files = readdirSync(dir).filter((f) => f.endsWith(".json")).sort();
  expect(files).toHaveLength(11);
  for (const file of files) {
    const data = JSON.parse(readFileSync(join(dir, file), "utf8"));
    for (const key of ["loading", "timedOut"] as const) {
      const value = data.reportContents?.[key];
      expect(typeof value, `${file} reportContents.${key}`).toBe("string");
      expect(value.trim().length, `${file} reportContents.${key}`).toBeGreaterThan(0);
      expect(value, `${file} reportContents.${key}`).not.toContain("\u2014");
    }
  }
});
