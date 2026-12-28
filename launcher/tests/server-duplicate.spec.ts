// "Duplicate" (1.0.0, requiredfield): from the ··· menu in the list and from Overview, one dialog filled with a free id,
// folder and port, the world off at first, the copy as it runs, and a failure that leaves nothing.
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, route = "/servers", query = "") {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/?servers=3${query}#${route}`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}
const row = (page: Page, name: string) => page.getByRole("table", { name: "Servers" }).getByRole("row").filter({ hasText: name });

test("from the list: a copy with its own id, folder and port, without the world, opens at the end", async ({ page }) => {
  await open(page);
  await row(page, "Hollow Lab").getByRole("button", { name: "More actions for Hollow Lab" }).click();
  await page.getByRole("menuitem", { name: "Duplicate…" }).click();
  const dialog = page.getByRole("dialog", { name: "Duplicate Hollow Lab" });
  await expect(dialog.getByLabel("Name", { exact: true })).toBeFocused();
  await expect(dialog.getByLabel("Name", { exact: true })).toHaveValue("Hollow Lab (copy)");
  await expect(dialog.locator("#dup-id")).toHaveValue("hollow-lab-copy");
  await expect(dialog.locator("#dup-dir")).toHaveValue(/\/hollow-lab-copy$/);
  await expect(dialog.getByRole("switch", { name: "With a copy of the world" })).not.toBeChecked();
  await expect(dialog.getByTestId("duplicate-room")).toContainText("are free there");
  // a taken id holds the button and says whose it is
  await dialog.locator("#dup-id").fill("ember-isles");
  await expect(dialog).toContainText("Ember Isles has this id already.");
  await expect(dialog.getByRole("button", { name: "Duplicate", exact: true })).toBeDisabled();
  await dialog.locator("#dup-id").fill("mod-lab");
  await dialog.getByRole("button", { name: "Duplicate", exact: true }).click();

  const running = page.getByRole("dialog", { name: "Duplicating as Hollow Lab (copy)" });
  await expect(running.getByTestId("duplicate-result")).toContainText("new passwords");
  await expect(page.locator(".k-servers")).toContainText(/Duplicated in /);
  await running.getByText("1 thing that signs someone in was not copied").click();
  await expect(running).toContainText("kiln/config/discord-bridge.json webhook");
  await running.getByRole("button", { name: "Open the server" }).click();
  await expect(page).toHaveURL(/#\/servers\/mod-lab\/overview/);
  await expect(page.getByRole("heading", { name: "Hollow Lab (copy)" })).toBeVisible();
});

test("from the Overview of a running server, with the world of its last save", async ({ page }) => {
  await open(page, "/servers/ember-isles/overview");
  await page.getByTestId("server-duplicate").click();
  const dialog = page.getByRole("dialog", { name: "Duplicate Ember Isles" });
  await expect(dialog).toContainText("the world as of its last save");
  await dialog.locator("label.k-toggle").click();
  await dialog.getByRole("button", { name: "Duplicate", exact: true }).click();
  await expect(page.getByTestId("duplicate-result")).toBeVisible();
  await expect(page.getByRole("dialog")).toContainText("the settings and the world");
  await page.getByRole("dialog").getByRole("button", { name: "Close" }).last().click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
});

test("a copy that stops says why, leaves nothing, and Try again makes it", async ({ page }) => {
  await open(page, "/servers", "&duplicateFails");
  await row(page, "Hollow Lab").getByRole("button", { name: "More actions for Hollow Lab" }).click();
  await page.getByRole("menuitem", { name: "Duplicate…" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Duplicate", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Duplicating as Hollow Lab (copy)" });
  await expect(dialog).toContainText("not enough free space");
  await expect(dialog).toContainText("Nothing of the copy is left, and Hollow Lab is as it was.");
  // no new row; Recent says what it was
  await expect(page.getByRole("table", { name: "Servers" })).not.toContainText("hollow-lab-copy");
  await expect(page.locator(".k-servers")).toContainText(/Duplicate failed after .+: not enough free space/);
  await dialog.getByRole("button", { name: "Try again" }).click();
  await expect(dialog.getByTestId("duplicate-result")).toBeVisible();
});

test("a remote server has no Duplicate", async ({ page }) => {
  await open(page);
  await row(page, "Frostwood").getByRole("button", { name: "More actions for Frostwood" }).click();
  await expect(page.getByRole("menuitem").first()).toBeVisible();
  await expect(page.getByRole("menuitem", { name: "Duplicate…" })).toHaveCount(0);
});
