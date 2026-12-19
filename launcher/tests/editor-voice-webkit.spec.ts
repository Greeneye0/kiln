// The creator's voice clips (Game art looks/voice/<id>.wav: QOA decoded by kiln_manage::gameart) in WebKit, the engine
// of the Linux and macOS launcher, served as the launcher's kiln-asset protocol serves them (src-tauri/src/assets.rs
// serve(): the whole file with its type, no Range answers). Needs an editor art folder made from a game:
//   KILN_LOOK_ART=<editor art folder> bun x playwright test tests/editor-voice-webkit.spec.ts
// Skipped without it (the art is the game's, never committed). The clips play muted: a test makes no sound.
import { expect, test } from "@playwright/test";
import { existsSync, readFileSync, statSync } from "node:fs";
import { join, normalize } from "node:path";

const ART = process.env.KILN_LOOK_ART;
test.skip(!ART || !existsSync(join(ART, "looks", "voice")), "needs KILN_LOOK_ART: an editor art folder with looks/voice/");
test.use({ browserName: "webkit", launchOptions: {} });

// assets.rs mime()
const TYPES: Record<string, string> = { webp: "image/webp", png: "image/png", ttf: "font/ttf", woff2: "font/woff2", json: "application/json", wav: "audio/wav" };

type Play = { src: string; state: string; t: number; duration: number; error?: number };

test("the Voice tab's clips load and play in WebKit as the launcher serves them", async ({ page }) => {
  await page.route("**/assets-local/editor/**", (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname.replace(/^\/assets-local\/editor\//, ""));
    const path = normalize(join(ART!, rel));
    if (!path.startsWith(normalize(ART!)) || !existsSync(path) || !statSync(path).isFile()) return route.fulfill({ status: 404, body: "" });
    const type = TYPES[path.split(".").pop()!.toLowerCase()] ?? "application/octet-stream";
    return route.fulfill({ status: 200, body: readFileSync(path), contentType: type, headers: { "Access-Control-Allow-Origin": "*", "Cache-Control": "max-age=3600" } });
  });
  await page.goto("/#/editor");
  await expect(page.locator(".k-page-title")).toContainText("Aldric", { timeout: 20_000 });
  expect(await page.evaluate(() => new Audio().canPlayType("audio/wav"))).not.toBe("");

  // every play() is recorded and muted (the clip still decodes and its time runs)
  await page.evaluate(() => {
    const w = window as unknown as { __plays: Play[] };
    w.__plays = [];
    const play = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function (this: HTMLMediaElement) {
      const rec: Play = { src: this.src, state: "pending", t: 0, duration: 0 };
      w.__plays.push(rec);
      this.muted = true;
      this.addEventListener("timeupdate", () => { rec.t = Math.max(rec.t, this.currentTime); rec.duration = this.duration; });
      this.addEventListener("error", () => { rec.error = this.error?.code; });
      const p = play.call(this);
      p.then(() => { rec.state = "playing"; }, (e: Error) => { rec.state = `rejected: ${e.name}`; });
      return p;
    };
  });
  const plays = () => page.evaluate(() => (window as unknown as { __plays: Play[] }).__plays);

  await page.getByRole("tab", { name: "Appearance", exact: true }).click();
  await page.locator('[data-look-tab="voice"]').first().click();
  // the header's play button shows once WebKit has read a clip (Appearance.jsx useVoice's probe)
  const button = page.locator(".ke-le-play");
  await expect(button).toBeVisible();
  await button.click();
  await expect.poll(async () => (await plays())[0], { timeout: 15_000 }).toMatchObject({ state: "playing" });
  await expect.poll(async () => (await plays())[0].t, { timeout: 15_000 }).toBeGreaterThan(0.2);
  const first = (await plays())[0];
  expect(first.src).toMatch(/\/looks\/voice\/[0-9a-f]{8}\.wav$/);
  expect(first.duration).toBeGreaterThan(0.5);
  expect(first.error).toBeUndefined();

  // picking another voice plays its own clip
  const tiles = page.locator('[data-look-panel="voice"] .ke-lt');
  await tiles.nth(2).click();
  await expect.poll(async () => (await plays()).length, { timeout: 10_000 }).toBe(2);
  await expect.poll(async () => (await plays())[1], { timeout: 15_000 }).toMatchObject({ state: "playing" });
  await expect.poll(async () => (await plays())[1].t, { timeout: 15_000 }).toBeGreaterThan(0.2);
  const second = (await plays())[1];
  expect(second.src).toMatch(/\/looks\/voice\/[0-9a-f]{8}\.wav$/);
  expect(second.src).not.toBe(first.src);
});
