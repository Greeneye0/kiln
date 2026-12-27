// A mod's settings form (ui/SchemaForm.tsx) with [ShowWhen] and [Collapsed] (mod API 1.0.0): a setting that needs another one
// is greyed out with the line that says which, a hidden one is left out, and the sections open and close by the pointer and the
// keys; what the file holds stays. Browser mock only (`__kilnMock.addConfig`).
import { expect, test, type Page } from "@playwright/test";

const SHOTS = process.env.KILN_SHOTS_DIR;
const names = ["fountain", "waterfall", "river", "rain", "mist"];
const only = { path: "", values: ["Fountain", "Cascade"] };
const schema = {
  format: 1, source: "kiln", file: "water-works.json", valueFormat: "jsonc", id: "water-works", mod: "new-items", modVersion: "1.0.0", kind: "client",
  written: null, kiln: null,
  sections: names.map((n) => ({ path: n, comment: null, synced: false, ...(n === "fountain" ? {} : { collapsed: true }) })),
  entries: names.flatMap((n) => [
    { path: `${n}.enabled`, type: "bool", comment: "Show this effect", default: true, requiresRestart: false, synced: false },
    { path: `${n}.motion`, type: "enum", comment: "How the water moves", default: "Still", requiresRestart: false, synced: false, options: ["Still", "Fountain", "Cascade"] },
    { path: `${n}.height`, type: "int", comment: "How high the water rises", default: 4, requiresRestart: false, synced: false, min: 1, max: 20, showWhen: { ...only, path: `${n}.motion` } },
    { path: `${n}.spread`, type: "int", comment: "How far it falls from the middle", default: 2, requiresRestart: false, synced: false, min: 0, max: 10, showWhen: { ...only, path: `${n}.motion`, hide: true } },
    { path: `${n}.count`, type: "int", default: 1, min: 1, max: 5 },
    { path: `${n}.double`, type: "bool", default: false, showWhen: { path: `${n}.count`, values: [2] } },
  ]),
};

async function open(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate((s) => {
    const mock = (window as unknown as { __kilnMock: { addConfig: (...a: unknown[]) => void } }).__kilnMock;
    mock.addConfig({ profile: "ember-run" }, s.file, s.mod, s, { fountain: { height: 9 }, river: { height: 7 } });
    location.hash = "#/mods/configs";
  }, schema);
  await page.getByRole("listbox", { name: "Config files" }).getByRole("option").filter({ hasText: "water-works" }).click();
}

test("greyed out settings say what they need, sections open and close", async ({ page }) => {
  await open(page);
  const head = (n: string) => page.getByRole("button", { name: n, exact: true });
  await expect(head("Fountain")).toHaveAttribute("aria-expanded", "true");
  await expect(head("River")).toHaveAttribute("aria-expanded", "false");
  const height = page.locator(".k-sform-row", { hasText: "fountain.height" });
  await expect(height.getByText("Only used while Motion is Fountain or Cascade")).toBeVisible();
  await expect(height.getByRole("spinbutton").or(height.getByRole("slider")).first()).toBeDisabled();
  await expect(page.getByText("fountain.spread")).toHaveCount(0);
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/launcher-sections.png` });

  // the keys open a closed section, and it has its own state
  await head("River").focus();
  await page.keyboard.press("Enter");
  await expect(head("River")).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByText("river.height")).toBeVisible();
  await expect(page.getByText("waterfall.height")).toHaveCount(0);

  // Reset works on a greyed out setting, too
  await height.getByRole("button", { name: /^Reset/ }).click();
  await expect(height.getByRole("button", { name: /^Reset/ })).toHaveCount(0);
});

test("a dependency follows a slider before release and an uncommitted number before Escape", async ({ page }) => {
  await open(page);
  const slider = page.getByRole("slider", { name: "fountain.count" });
  const child = page.locator(".k-sform-row", { hasText: "fountain.double" });
  await expect(child).toHaveClass(/unused/);
  await slider.focus();
  await page.keyboard.down("ArrowRight");
  await expect(slider).toHaveValue("2");
  await expect(child).not.toHaveClass(/unused/);
  await page.keyboard.up("ArrowRight");
  const box = page.getByRole("textbox", { name: "fountain.count" });
  await expect(box).toHaveValue("2");
  await box.fill("3");
  await expect(child).toHaveClass(/unused/);
  await box.press("Escape");
  await expect(box).toHaveValue("2");
  await expect(child).not.toHaveClass(/unused/);
});
