// A mod's settings form (ui/SchemaForm.tsx) with [ShowWhen] and [Collapsed] (mod API 1.0.0): a setting that needs another one
// appears when picked or stays greyed with a short hint, and the sections open and close by the pointer and the
// keys; what the file holds stays. Browser mock only (`__kilnMock.addConfig`).
import { expect, test, type Page } from "@playwright/test";

const SHOTS = process.env.KILN_SHOTS_DIR;
const names = ["fountain", "waterfall", "river", "rain", "mist"];
const only = { path: "", values: ["Fountain", "Cascade"] };
const schema = (sample: boolean) => ({
  format: 1, source: "kiln", file: "water-works.json", valueFormat: "jsonc", id: "water-works", mod: "new-items", modVersion: "1.0.0", kind: "client",
  written: null, kiln: null,
  sections: names.map((n) => ({ path: n, comment: null, synced: false, ...(n === "fountain" ? {} : { collapsed: true }) })),
  entries: names.flatMap((n) => [
    { path: `${n}.enabled`, type: "bool", comment: "Show this effect", default: true, requiresRestart: false, synced: false },
    { path: `${n}.motion`, type: "enum", comment: "How the water moves", default: "Still", requiresRestart: false, synced: false, options: ["Still", "Fountain", "Cascade"] },
    { path: `${n}.height`, type: "int", comment: "How high the water rises", default: 4, requiresRestart: false, synced: false, min: 1, max: 20, showWhen: { ...only, path: `${n}.motion` } },
    { path: `${n}.spread`, type: "int", comment: "How far it falls from the middle", default: 2, requiresRestart: false, synced: false, min: 0, max: 10, showWhen: { ...only, path: `${n}.motion` } },
    ...(sample ? [{ path: `${n}.self_glow`, type: "bool", default: false }] : [
      { path: `${n}.count`, type: "int", default: 1, min: 1, max: 5 },
      { path: `${n}.double`, type: "bool", default: false, showWhen: { path: `${n}.count`, values: [2], greyed: true } },
    ]),
    { path: `${n}.glow`, type: "int", comment: "Glow strength (%)", default: 40, min: 0, max: 100, step: 5, showWhen: { path: `${n}.self_glow`, values: [true] } },
    // Also exercise a controller below its dependent, so changing it moves its row in the document.
    ...(!sample ? [{ path: `${n}.self_glow`, type: "bool", default: false }] : []),
    { path: `${n}.view_distance`, type: "int", default: 80, min: 10, max: 200 },
  ]),
});

async function open(page: Page, sample = false) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(({ s, sample }) => {
    const mock = (window as unknown as { __kilnMock: { addConfig: (...a: unknown[]) => void } }).__kilnMock;
    mock.addConfig({ profile: "ember-run" }, s.file, s.mod, s, sample ? { river: { motion: "Fountain" } } : { fountain: { height: 9 }, river: { height: 7 } });
    location.hash = "#/mods/configs";
  }, { s: schema(sample), sample });
  await page.getByRole("listbox", { name: "Config files" }).getByRole("option").filter({ hasText: "water-works" }).click();
}

test("greyed out settings say what they need, sections open and close", async ({ page }) => {
  await open(page);
  const head = (n: string) => page.getByRole("button", { name: n, exact: true });
  await expect(head("Fountain")).toHaveAttribute("aria-expanded", "true");
  await expect(head("River")).toHaveAttribute("aria-expanded", "false");
  const height = page.locator(".k-sform-row", { hasText: "fountain.height" });
  await expect(height).toHaveCount(0);
  await expect(page.getByText("fountain.spread")).toHaveCount(0);
  await expect(head("River").locator("..")).not.toContainText("Changed");

  // the keys open a closed section, and it has its own state
  await head("River").focus();
  await page.keyboard.press("Enter");
  await expect(head("River")).toHaveAttribute("aria-expanded", "true");
  await expect(page.getByText("river.motion")).toBeVisible();
  await expect(page.getByText("waterfall.motion")).toHaveCount(0);

  // Reset works on a greyed out setting, too
  const filter = page.getByPlaceholder("Filter", { exact: true });
  await filter.fill("height");
  await expect(height.getByText("Only with Motion: Fountain / Cascade")).toBeVisible();
  await expect(height.getByRole("slider")).toBeDisabled();
  await height.getByRole("button", { name: /^Reset/ }).click();
  await expect(height.getByRole("button", { name: /^Reset/ })).toHaveCount(0);
  await filter.clear();
  await expect(height).toHaveCount(0);
  await expect(head("River")).toHaveAttribute("aria-expanded", "true");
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

test("a keyboard toggle keeps focus and its row's place as the row under it appears and disappears", async ({ page }) => {
  await open(page);
  const toggle = page.getByRole("switch", { name: "fountain.self_glow" });
  const rowTop = () => page.locator('[data-setting="fountain.self_glow"]').evaluate((el) => el.getBoundingClientRect().top);
  await toggle.focus();
  const top = await rowTop();
  await page.keyboard.press("Space");
  await expect(toggle).toBeChecked();
  await expect(page.getByRole("slider", { name: "fountain.glow" })).toBeEnabled();  // the class has it above the switch
  await expect(page.locator('[data-setting="fountain.self_glow"] + [data-setting="fountain.glow"]')).toBeVisible();
  await expect(toggle).toBeFocused();
  expect(await rowTop()).toBeCloseTo(top, 0);
  const switchTop = await toggle.evaluate((el) => el.getBoundingClientRect().top);
  await page.keyboard.press("Space");
  await expect(page.getByText("fountain.glow", { exact: true })).toHaveCount(0);
  await expect(toggle).toBeFocused();
  // (its own "Default ... Reset" line went too: the switch is what stays)
  await expect.poll(() => toggle.evaluate((el) => el.getBoundingClientRect().top)).toBeCloseTo(switchTop, 0);
});

test("the focused control keeps its place as rows appear above it", async ({ page }) => {
  await open(page);
  const slider = page.getByRole("slider", { name: "fountain.view_distance" });
  await slider.focus();
  const top = await slider.evaluate((el) => el.getBoundingClientRect().top);
  // without moving the focus, as when a server's values change
  await page.getByRole("switch", { name: "fountain.self_glow" }).evaluate((el: HTMLElement) => el.click());
  await expect(page.getByRole("slider", { name: "fountain.glow" })).toBeEnabled();
  await expect(slider).toBeFocused();
  await expect.poll(() => slider.evaluate((el) => el.getBoundingClientRect().top)).toBeCloseTo(top, 0);
});

test("resetting a switch while its dependent row has focus returns focus to the switch", async ({ page }) => {
  await open(page);
  const toggle = page.getByRole("switch", { name: "fountain.self_glow" });
  await toggle.press("Space");
  const glow = page.getByRole("slider", { name: "fountain.glow" });
  await expect(glow).toBeEnabled();
  await glow.focus();
  // Trigger Reset without moving focus, as when values change outside the focused control.
  await page.getByRole("button", { name: "Reset Self glow" }).evaluate((button: HTMLButtonElement) => button.click());
  await expect(glow).toHaveCount(0);
  await expect(toggle).toBeFocused();
});

test("only the picked options and search matches show their extra settings", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1080 });
  await open(page, true);
  const keys = page.locator(".k-sform-key");
  await expect(keys).toHaveText(["fountain.enabled", "fountain.motion", "fountain.self_glow", "fountain.view_distance"]);
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/launcher-tree-still.png`, animations: "disabled" });
  const filter = page.getByPlaceholder("Filter", { exact: true });
  await filter.fill("height");
  await expect(page.getByText("Only with Motion: Fountain / Cascade")).toHaveCount(names.length - 1);
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/launcher-tree-search.png`, animations: "disabled" });
  await filter.clear();
  await page.locator("#sf-fountain-motion").selectOption("Fountain");
  await expect(page.getByRole("slider", { name: "fountain.height" })).toBeEnabled();
  await page.locator('label.k-toggle[for="sf-fountain-self-glow"]').click();
  await expect(page.getByRole("slider", { name: "fountain.glow" })).toBeEnabled();
  if (SHOTS) await page.screenshot({ path: `${SHOTS}/launcher-tree-picked.png`, animations: "disabled" });
});

test("a setting's arrow says what shows under it, by the pointer and by the keys, until the setting changes", async ({ page }) => {
  await open(page, true);
  const arrow = page.getByRole("button", { name: "Motion", exact: true });
  const keys = page.locator(".k-sform-key");
  const still = ["fountain.enabled", "fountain.motion", "fountain.self_glow", "fountain.view_distance"];
  const all = ["fountain.enabled", "fountain.motion", "fountain.height", "fountain.spread", "fountain.self_glow", "fountain.view_distance"];
  const left = (name: string) => page.locator(".k-sform-label label", { hasText: new RegExp(`^${name}$`) }).first().evaluate((el) => el.getBoundingClientRect().left);
  await expect(keys).toHaveText(still);
  await expect(arrow).toHaveAttribute("aria-expanded", "false");
  const [name, box] = [await left("Motion"), await arrow.boundingBox()];
  expect(await left("Enabled")).toBe(name);

  await arrow.click();
  await expect(keys).toHaveText(all);
  await expect(arrow).toHaveAttribute("aria-expanded", "true");
  await expect(arrow).toBeFocused();
  await expect(page.getByText("Only with Motion: Fountain / Cascade")).toHaveCount(2);
  await expect(page.getByRole("slider", { name: "fountain.height" })).toBeDisabled();
  expect(await left("Motion")).toBe(name);
  expect(await arrow.boundingBox()).toEqual(box);
  expect(await left("Height")).toBe(name + 18);
  await page.keyboard.press("Enter");
  await expect(keys).toHaveText(still);
  await page.keyboard.press("Space");
  await expect(keys).toHaveText(all);

  // the option picked: by itself again, and the rows can be changed
  await page.locator("#sf-fountain-motion").selectOption("Fountain");
  const height = page.getByRole("slider", { name: "fountain.height" });
  await expect(height).toBeEnabled();
  await height.focus();
  await arrow.click();
  await expect(keys).toHaveText(still);
  await expect(arrow).toBeFocused();
  await expect(arrow).toHaveAttribute("aria-expanded", "false");
  await page.locator("#sf-fountain-motion").selectOption("Cascade");
  await expect(keys).toHaveText(all);
  await expect(arrow).toHaveAttribute("aria-expanded", "true");
});
