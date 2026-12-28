// "Join at" on a local server's page (1.0.0, Goose): this PC, the home network and VPN addresses and the UDP port, each
// with a copy button, and what friends from outside need. A remote server keeps its page as it was.
import { expect, test, type Page } from "@playwright/test";

async function open(page: Page, id: string, size = { width: 1440, height: 900 }) {
  await page.setViewportSize(size);
  await page.goto(`/?servers=3#/servers/${id}/overview`);
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("a local server says where it is joined, and every value copies by itself", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  await open(page, "hollow-lab");
  const join = page.getByRole("region", { name: "Join at" });
  await expect(join.locator("dl > div")).toHaveCount(5);
  await expect(join.locator('[data-kind="this-pc"]')).toContainText("127.0.0.1");
  // two adapters of the home network: their names tell them apart
  await expect(join.locator('[data-kind="network"]').first()).toContainText("Home network (enp5s0)");
  await expect(join.locator('[data-kind="network"]').nth(1)).toContainText("192.168.1.31");
  await expect(join.locator('[data-kind="vpn"]')).toContainText("VPN (tailscale0)");
  await expect(join).toContainText("Search by IPv4");
  await expect(join).toContainText("The server answers there once it runs.");
  const port = (await join.locator('[data-kind="port"] .k-mono').textContent())!;
  await expect(join).toContainText(`UDP port ${port} forwarded to this PC`);

  await join.getByRole("button", { name: "Copy 192.168.1.23" }).press("Enter");
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe("192.168.1.23");
  await join.getByRole("button", { name: `Copy port ${port}` }).click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(port);
});

test("a running server drops the hint, a remote one has no addresses here", async ({ page }) => {
  await open(page, "ember-isles");
  await expect(page.getByTestId("server-join")).toBeVisible();
  await expect(page.getByTestId("server-join")).not.toContainText("once it runs");
  await open(page, "frostwood");
  await expect(page.locator(".k-sstats")).toBeVisible();
  await expect(page.getByTestId("server-join")).toHaveCount(0);
});

test("a narrow window: the rows wrap and nothing is cut off", async ({ page }) => {
  await open(page, "hollow-lab", { width: 900, height: 700 });
  const join = page.getByTestId("server-join");
  await expect(join).toBeVisible();
  expect(await join.evaluate((el) => [el, ...el.querySelectorAll("*")].every((x) => x.scrollWidth <= x.clientWidth + 1 || getComputedStyle(x).display === "inline"))).toBe(true);
});
