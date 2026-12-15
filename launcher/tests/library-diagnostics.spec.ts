import { expect, test } from "@playwright/test";
import boot from "../../schema/examples/state-boot.json" with { type: "json" };
import shop from "../../schema/fixtures/libraries/shop.json" with { type: "json" };
import market from "../../schema/fixtures/libraries/market.json" with { type: "json" };
import mint from "../../schema/fixtures/libraries/data/mint.json" with { type: "json" };
import orchard from "../../schema/fixtures/libraries/peers/orchard.json" with { type: "json" };
import mismatch from "../../schema/fixtures/libraries/state/mismatch.json" with { type: "json" };
import ordered from "../../schema/fixtures/libraries/state/ordered.json" with { type: "json" };
import unmatched from "../../schema/fixtures/libraries/state/unmatched.json" with { type: "json" };
import dependency from "../../schema/fixtures/libraries/state/dependency.json" with { type: "json" };

for (const { name, manifest, state, stale } of [
  { name: "Market", manifest: market, state: ordered, stale: false },
  { name: "Market", manifest: market, state: unmatched, stale: false },
  { name: "Shop", manifest: shop, state: mismatch, stale: false },
  { name: "Shop", manifest: shop, state: mismatch, stale: true },
  { name: "Shop", manifest: shop, state: dependency, stale: false },
]) {
  const kind = state === dependency ? " and a failed dependency" : state === unmatched ? " and an unmatched request" : "";
  test(`library details for ${name} with ${stale ? "another" : "the matching"} boot${kind}`, async ({ page }) => {
    await page.setViewportSize({ width: 1024, height: 660 });
    await page.addInitScript(({ example, mods, other }) => {
      const result = {
        boot: { ...example, pid: mods.pid, side: mods.side, written: mods.written },
        mods: { ...mods, bootId: other ? "0".repeat(32) : example.bootId },
        stale: true, native: null,
      };
      Object.assign(window, { __kilnMockPlans: { launch_state: Array(30).fill({ result }) } });
    }, { example: boot, mods: state, other: stale });
    await page.goto("/#/about");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await page.waitForFunction(() => "__kilnMock" in window);
    await page.evaluate(({ title, mod, consumer }) => {
      const mock = (window as unknown as { __kilnMock: {
        addLibraryMod(kind: string, m: Record<string, unknown>): unknown;
        profileMod(profile: string, mod: unknown): void;
      } }).__kilnMock;
      const ref = mock.addLibraryMod("kiln", { ...mod, name: title, side: "both" });
      mock.profileMod("ember-run", ref);
      if (title === "Market") {
        const shopRef = mock.addLibraryMod("kiln", { ...consumer, name: "Shop", side: "both" });
        mock.profileMod("ember-run", shopRef);
      }
      location.hash = "#/";
    }, { title: name, mod: manifest, consumer: shop });
    await page.locator(".k-hero .k-mod-name").filter({ hasText: new RegExp(`^${name}$`) }).click();
    const recorded = page.getByTestId("mod-library-snapshot");
    const declared = page.getByTestId("mod-library-declared");
    await declared.locator("summary").click();
    await expect(declared).toContainText("market:api.quote");
    await expect(declared).toContainText(name === "Market" ? "Used by shop 1.0.0" : "No local copy");
    await expect(declared).toContainText("market ^2.3");
    await expect(declared).toContainText("Restart");
    expect(await declared.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();
    if (stale) {
      await expect(recorded).toHaveCount(0);
      return;
    }
    await expect(recorded).toContainText("Last start");
    if (state === unmatched) {
      await expect(recorded).toContainText("no matching listener");
      await expect(recorded).toContainText("priority 0 · 1 unmatched “after” request");
      await expect(recorded).not.toContainText("loyalty");
    } else if (name === "Market") {
      await expect(recorded).toContainText("loyalty > guild");
      await expect(recorded).toContainText("priority 0 · after loyalty");
    } else if (state === dependency) {
      await expect(recorded).toContainText("shop → market → catalog → price-index");
      await expect(recorded).toContainText("Check price-index and its version");
      await expect(recorded).not.toContainText("private-catalog-folder");
    } else {
      await expect(recorded).toContainText("shop → market");
      await expect(recorded).toContainText("Check units. Update the consumer");
    }
    expect(await recorded.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();
  });
}

test("cold data and remote client declarations remain distinct at Deck width", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto("/#/about");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.waitForFunction(() => "__kilnMock" in window);
  await page.evaluate(({ currency, server }) => {
    const mock = (window as unknown as { __kilnMock: {
      addLibraryMod(kind: string, m: Record<string, unknown>): unknown;
      profileMod(profile: string, mod: unknown): void;
    } }).__kilnMock;
    for (const m of [currency, server]) {
      const ref = mock.addLibraryMod("kiln", { ...m, name: m.id === "mint" ? "Mint" : "Orchard", side: "both" });
      mock.profileMod("ember-run", ref);
    }
    location.hash = "#/";
  }, { currency: mint, server: orchard });
  const panel = page.getByTestId("mod-library-declared");
  for (const title of ["Mint", "Orchard"]) {
    await page.locator(".k-hero .k-mod-name").filter({ hasText: new RegExp(`^${title}$`) }).click();
    if (!await panel.evaluate(el => el.hasAttribute("open"))) await panel.locator("summary").click();
    if (title === "Mint") {
      await expect(panel).toContainText("Data pack · amber ^1.0");
      await expect(panel).toContainText("Restart to apply changes to amber.");
      await expect(panel).not.toContainText("amber:coin");
    } else {
      await expect(panel).toContainText("Required on each client · stall ^1.1");
      await expect(panel).toContainText("stall:api.display ^1");
      await expect(panel).not.toContainText("No local copy");
    }
    await expect(page.getByTestId("mod-library-snapshot")).toHaveCount(0);
    expect(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1)).toBeTruthy();
  }
});
