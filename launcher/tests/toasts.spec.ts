// Notices that stay until closed (errors, and recovery notices pushed with `ms: 0`): pushing the same one again does
// not stack a copy, many of them stay a bounded stack without losing any notice's text, and the newest is in view
// however many came before it (ui/Toast.tsx).
import { expect, test, type Page } from "@playwright/test";

async function shell(page: Page) {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
}

test("the same persistent notice pushed again shows once, as the newest", async ({ page }) => {
  await shell(page);
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    for (let i = 0; i < 3; i++) {
      toast.info("Some mod folders were kept", "mods/edited-addon: player-settings.json was added by the player. These mods may still run.", { ms: 0 });
      toast.error({ code: "io", message: "permission denied" }, "Could not remove Edited Addon");
    }
    toast.info("Another notice", "with its own text", { ms: 0 });
    toast.error({ code: "io", message: "permission denied" }, "Could not remove Edited Addon");
  });
  const kept = page.locator(".k-toast", { hasText: "Some mod folders were kept" });
  await expect(kept).toHaveCount(1);
  await expect(kept).toContainText("mods/edited-addon: player-settings.json was added by the player");
  await expect(kept).toContainText("(3 times)");
  const failed = page.locator(".k-toast", { hasText: "Could not remove Edited Addon" });
  await expect(failed).toHaveCount(1);
  await expect(page.locator(".k-toast").last()).toContainText("Could not remove Edited Addon");
});

test("many persistent notices stay a bounded stack and every one's text stays readable", async ({ page }) => {
  await shell(page);
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    toast.info("Some mod folders were kept", "mods/edited-addon: player-settings.json was added by the player.", { ms: 0 });
    for (let i = 0; i < 20; i++) toast.error({ code: "io", message: `permission denied on mods/mod-${i}` }, `Could not remove Mod ${i}`);
  });
  const stack = page.locator(".k-toasts");
  expect(await stack.locator(".k-toast").count()).toBeLessThanOrEqual(8);
  for (let i = 0; i < 20; i++) {
    await expect(stack).toContainText(`Could not remove Mod ${i}`, { useInnerText: true });
    await expect(stack).toContainText(`permission denied on mods/mod-${i}`, { useInnerText: true });
  }
  await expect(stack).toContainText("mods/edited-addon: player-settings.json was added by the player.", { useInnerText: true });
});

test("a new error is in view however many notices came before it", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 600 });
  await shell(page);
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    for (let i = 0; i < 8; i++) toast.info(`Recovery ${i}`, "Review the retained mod folder mods/edited-addon before restarting the standalone loader.", { ms: 0 });
  });
  await expect(page.locator(".k-toast", { hasText: "Recovery 0" })).toBeVisible();
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    toast.error({ code: "io", message: "permission denied" }, "Clean up failed for Edited Addon");
  });
  await expect(page.locator(".k-toast", { hasText: "Clean up failed for Edited Addon" })).toBeInViewport();
});

// The player's report: a notice took the left half of the screen. A long detail shows its first lines; "Show all"
// opens the rest, which scrolls inside the toast; the stack never takes more than 60% of the window.
test("a long notice shows its first lines and opens the rest on request", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    const lines = Array.from({ length: 14 }, (_, i) => `shroudforge:mod-${i}: the game uses your own folder /home/player/.local/share/Steam/steamapps/common/Enshrouded/mods/Mod-${i} for this mod; Kiln leaves it as it is.`);
    toast.info("Notes on your mods", lines.join(" "), { ms: 0 });
  });
  const t = page.locator(".k-toast", { hasText: "Notes on your mods" });
  const detail = t.locator(".k-toast-detail");
  const collapsed = (await detail.boundingBox())!.height;
  expect(collapsed).toBeLessThan(100);
  await expect(detail).toContainText("Mod-13"); // all of the text is there, only cut
  await t.getByRole("button", { name: "Show all" }).click();
  const open = (await detail.boundingBox())!.height;
  expect(open).toBeGreaterThan(collapsed);
  expect(open).toBeLessThanOrEqual(860 * 0.4 + 1);
  await t.getByRole("button", { name: "Show less" }).click();
  expect((await detail.boundingBox())!.height).toBeLessThan(100);
  // many of them: the stack stays within 60% of the window
  await page.evaluate(async () => {
    const { toast } = await import("/src/ui/Toast.tsx");
    for (let i = 0; i < 8; i++) toast.info(`Kept ${i}`, "mods/a: changed. ".repeat(40), { ms: 0 });
  });
  expect((await page.locator(".k-toasts").boundingBox())!.height).toBeLessThanOrEqual(860 * 0.6 + 1);
});

// A stay-until-closed notice about a mod folder counts as seen only when the player closes it: one scrolled out of view
// in a tall stack (or on screen and never closed) comes again at the next activation; closed, it does not.
test("a safety notice above the fold of a tall stack comes again until the player closes it", async ({ page }) => {
  await page.goto("/#/");
  await page.locator(".k-splash").waitFor({ state: "detached" });
  const act = {
    gameId: "client-steam", profileId: "ember-run", generation: 9, pathMode: "z", profileJson: "/x", copied: 0, fingerprint: "kms1:00", activated: "2026-11-12T10:00:00Z",
    retained: [{ path: "mods/still-runs", reason: "files Kiln placed were changed. It is off in the profile, but ShroudForge may still load it.", mayRun: true, off: true }],
    warnings: Array.from({ length: 6 }, (_, i) => `shroudforge:m${i}: the game uses your own folder /games/Enshrouded/mods/Mod-${i} for this mod; Kiln leaves it as it is.`),
  };
  const notify = () => page.evaluate(async (a) => {
    await (await import("/src/shell/notices.ts")).notifyActivation(a as never);
    const { toast } = await import("/src/ui/Toast.tsx");
    for (let i = 0; i < 5; i++) toast.info(`Other ${i}`, "a long recovery text that takes the room of several lines. ".repeat(6), { ms: 0 });
  }, act);
  const quit = () => page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).useToasts.setState({ items: [] }); });
  const safety = page.locator(".k-toast", { hasText: "Some mod folders were kept" });
  await notify();
  await expect(safety).toHaveCount(1);
  // the stack is taller than its cap: the newest is in view, the safety notice above it is not
  await expect.poll(() => page.locator(".k-toasts").evaluate((e) => e.scrollTop)).toBeGreaterThan(0);
  const inView = await safety.evaluate((el) => { const b = el.getBoundingClientRect(); const s = el.parentElement!.getBoundingClientRect(); return b.bottom > s.top && b.top < s.bottom; });
  expect(inView).toBe(false);
  await quit();
  await notify();
  await expect(safety).toHaveCount(1);
  // the player closes it
  await safety.getByRole("button", { name: "Dismiss", exact: true }).click();
  await expect(safety).toHaveCount(0);
  await page.waitForTimeout(200);
  await quit();
  await notify();
  await expect(page.locator(".k-toast", { hasText: "Other 4" })).toHaveCount(1);
  await expect(safety).toHaveCount(0);
});

// (0.2.0-dev.33.12, HTR O1) "Close all": a tray behind the stack comes out from three cards on, never cut off by the
// stack's scroller; it closes every card shown at the click the way their close buttons do (onClosed), never their own
// buttons (Undo, Details), and a card pushed after the click stays. Both looks. (O3) A card with a detail has its
// buttons on a row under the text. (33.12 §3.3) A closed card leaves before the stack closes up behind it.
for (const look of ["classic", "new"] as const) {
  test.describe(`Close all, ${look === "new" ? "Hearth Dusk" : "Classic"}`, () => {
    const open = async (page: Page) => {
      await page.goto(`/?look=${look}#/`);
      await page.locator(".k-splash").waitFor({ state: "detached" });
      await expect.poll(() => page.evaluate(() => document.documentElement.dataset.look ?? "classic")).toBe(look);
    };
    const push = (page: Page, n: number, from = 0, prefix = "Kept folder") => page.evaluate(async ([n, from, prefix]) => {
      const { toast } = await import("/src/ui/Toast.tsx");
      for (let i = from; i < from + n; i++) toast.info(`${prefix} ${i}`, `mods/Mod-${i}: may still run.`, { ms: 0 });
    }, [n, from, prefix] as const);
    const tray = (page: Page) => page.locator(".k-toast-tray");
    /** The tray out and at rest (its spring has ended). */
    const settled = async (page: Page) => {
      await expect(tray(page)).toBeVisible();
      await expect.poll(() => tray(page).evaluate((e) => getComputedStyle(e).transform)).toBe("none");
    };
    const hitsTray = (page: Page) => tray(page).evaluate((e) => {
      const b = e.getBoundingClientRect();
      return !!document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2)?.closest(".k-toast-tray");
    });

    test("two cards: no tray; the third brings it out from behind the top card", async ({ page }) => {
      await open(page);
      await push(page, 2);
      await expect(page.locator(".k-toast")).toHaveCount(2);
      await expect(tray(page)).toHaveAttribute("aria-hidden", "true");
      await expect(tray(page)).toBeHidden();
      await push(page, 1, 2);
      await settled(page);
      await expect(tray(page)).not.toHaveAttribute("aria-hidden");
      await expect(tray(page)).toHaveAccessibleName("Close all 3 notices");
      await expect(tray(page)).toContainText("Close all");
      await expect(tray(page).locator(".k-toast-tray-count")).toHaveText("3");
      // tucked: its lower edge 10-16 px behind the top card, its right edge 10-14 px inside the cards'
      const t = (await tray(page).boundingBox())!;
      const top = (await page.locator(".k-toast").first().boundingBox())!;
      expect(t.y + t.height - top.y).toBeGreaterThanOrEqual(10);
      expect(t.y + t.height - top.y).toBeLessThanOrEqual(16);
      expect(top.x + top.width - (t.x + t.width)).toBeGreaterThanOrEqual(10);
      expect(top.x + top.width - (t.x + t.width)).toBeLessThanOrEqual(14);
      expect(await hitsTray(page)).toBe(true);
      // readable on both looks: the label and the count at least 4.5:1 on the tray
      const ratios = await tray(page).evaluate((e) => {
        const rgb = (c: string) => (c.match(/[\d.]+/g) ?? []).slice(0, 3).map(Number);
        const lum = (c: string) => { const [r, g, b] = rgb(c).map((v) => { const s = v / 255; return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
        const ratio = (a: string, b: string) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
        const pill = e.querySelector(".k-toast-tray-count")!;
        return [ratio(getComputedStyle(e).color, getComputedStyle(e).backgroundColor), ratio(getComputedStyle(pill).color, getComputedStyle(pill).backgroundColor)];
      });
      for (const r of ratios) expect(r).toBeGreaterThanOrEqual(4.5);
      // back below three: back in, out of reach
      await page.locator(".k-toast").first().getByRole("button", { name: "Dismiss", exact: true }).click();
      await expect(tray(page)).toHaveAttribute("aria-hidden", "true");
      await expect(tray(page)).toBeHidden();
    });

    test("nine notices at 1024×640: the stack scrolls and the tray stays whole and clickable", async ({ page }) => {
      await page.setViewportSize({ width: 1024, height: 640 });
      await open(page);
      await push(page, 9);
      await settled(page);
      const stack = page.locator(".k-toasts");
      expect(await stack.evaluate((e) => e.scrollHeight > e.clientHeight + 1)).toBe(true);
      await expect(tray(page)).toBeInViewport({ ratio: 0.6 });
      expect(await hitsTray(page)).toBe(true);
      await expect(tray(page).locator(".k-toast-tray-count")).toHaveText("9");
      await tray(page).click();
      await expect(page.locator(".k-toast")).toHaveCount(0);
      await expect(page.locator(".k-toast-gone")).toHaveCount(0);
      await expect(tray(page)).toBeHidden();
      await expect(page.locator(".k-toast-dock [aria-live]").last()).toHaveText("Closed 9 notices");
    });

    test("Close all closes every card shown at the click, runs onClosed, never Undo; a card 50 ms later stays", async ({ page }) => {
      await open(page);
      await page.evaluate(async () => {
        const { toast } = await import("/src/ui/Toast.tsx");
        const w = window as unknown as { __closed: number[]; __buttons: number };
        w.__closed = [];
        w.__buttons = 0;
        for (let i = 0; i < 4; i++)
          toast.ok(`Updated Mod ${i}`, `Greeneye's own loader is in package ${i}.`, { ms: 0, onClosed: () => w.__closed.push(i),
            actions: [{ label: "Undo", onClick: () => w.__buttons++ }, { label: "Details", onClick: () => w.__buttons++ }] });
        toast.error({ code: "io", message: "permission denied" }, "Could not remove Mod 9");
      });
      await settled(page);
      const out = await page.evaluate(async () => {
        const { toast } = await import("/src/ui/Toast.tsx");
        const t0 = performance.now();
        document.querySelector<HTMLButtonElement>(".k-toast-tray")!.click();
        await new Promise((r) => requestAnimationFrame(() => r(null)));
        const ghosts = [...document.querySelectorAll<HTMLElement>(".k-toast-gone")];
        const delays = ghosts.map((g) => g.style.getPropertyValue("--k-leave-delay"));
        const leave = ghosts.map((g) => [getComputedStyle(g).animationName, getComputedStyle(g).animationDuration]);
        await new Promise((r) => setTimeout(r, 50));
        toast.info("Came later", "after the click", { ms: 0 });
        while (document.querySelector(".k-toast-gone") && performance.now() - t0 < 5000) await new Promise((r) => setTimeout(r, 10));
        return { delays, leave, gone: performance.now() - t0 };
      });
      // top first, 28 ms apart, each 160 ms: 5 cards are gone by 272 ms (8 cards: 356 ms; the tray is in by 520 ms)
      expect(out.delays).toEqual(["0ms", "28ms", "56ms", "84ms", "112ms"]);
      for (const l of out.leave) expect(l).toEqual(["k-toast-out", "0.16s"]);
      expect(out.gone).toBeLessThan(5000);
      await expect(page.locator(".k-toast")).toHaveCount(1);
      await expect(page.locator(".k-toast")).toContainText("Came later");
      expect(await page.evaluate(() => (window as unknown as { __closed: number[] }).__closed)).toEqual([0, 1, 2, 3]);
      expect(await page.evaluate(() => (window as unknown as { __buttons: number }).__buttons)).toBe(0);
      await expect(tray(page)).toBeHidden();
    });

    test("the command palette's Close all notices is the tray's Close all, listed from one notice on", async ({ page }) => {
      await open(page);
      const pal = page.getByTestId("command-palette");
      const cmd = pal.locator('[data-command-id="act:close-notices"]');
      const palette = async (query: string) => {
        await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
        await page.keyboard.press("Control+k");
        await expect(pal).toBeVisible();
        await pal.locator(".k-cmd-input").fill(query);
      };
      // nothing to close: not listed
      await palette("close all notices");
      await expect(cmd).toHaveCount(0);
      await page.keyboard.press("Escape");
      await expect(pal).toHaveCount(0);
      // one card (below the tray's three) is enough for the command
      await page.evaluate(async () => {
        const { toast } = await import("/src/ui/Toast.tsx");
        const w = window as unknown as { __closed: number[]; __buttons: number };
        w.__closed = [];
        w.__buttons = 0;
        toast.ok("Updated Mod 0", "And its Kiln settings.", { ms: 0, onClosed: () => w.__closed.push(0), actions: [{ label: "Undo", onClick: () => w.__buttons++ }] });
      });
      await expect(page.locator(".k-toast")).toHaveCount(1);
      await expect(tray(page)).toBeHidden();
      await palette("close all notices");
      await expect(cmd).toBeVisible();
      await expect(cmd).toHaveAttribute("title", "1 notice open");
      await page.keyboard.press("Escape");
      // more: the command closes every card, runs every onClosed, never a card's own buttons
      await page.evaluate(async () => {
        const { toast } = await import("/src/ui/Toast.tsx");
        const w = window as unknown as { __closed: number[] };
        for (let i = 1; i < 4; i++) toast.info(`Kept folder ${i}`, `mods/Mod-${i}: may still run.`, { ms: 0, onClosed: () => w.__closed.push(i) });
      });
      await settled(page);
      await palette("close all notices");
      await expect(cmd).toHaveAttribute("title", "4 notices open");
      await cmd.click();
      await expect(pal).toHaveCount(0);
      await expect(page.locator(".k-toast")).toHaveCount(0);
      await expect(page.locator(".k-toast-gone")).toHaveCount(0);
      await expect(tray(page)).toBeHidden();
      expect(await page.evaluate(() => (window as unknown as { __closed: number[] }).__closed)).toEqual([0, 1, 2, 3]);
      expect(await page.evaluate(() => (window as unknown as { __buttons: number }).__buttons)).toBe(0);
      await expect(page.locator(".k-toast-dock [aria-live]").last()).toHaveText("Closed 4 notices");
    });

    test("keyboard: Tab reaches the tray, Enter closes all, focus goes back where it was", async ({ page }) => {
      await open(page);
      await push(page, 3);
      await settled(page);
      // a stand-in for whatever the player was on, right before the stack in the tab order
      await page.evaluate(() => {
        const b = document.createElement("button");
        b.id = "before-stack";
        b.textContent = "before";
        const dock = document.querySelector(".k-toast-dock")!;
        dock.parentElement!.insertBefore(b, dock);
        b.focus();
      });
      await page.keyboard.press("Tab");
      await expect(tray(page)).toBeFocused();
      await page.keyboard.press("Enter");
      await expect(page.locator(".k-toast")).toHaveCount(0);
      await expect(page.locator("#before-stack")).toBeFocused();
      await page.evaluate(() => document.getElementById("before-stack")?.remove());
    });

    test("reduced motion: the tray just shows, Close all is instant, nothing slides", async ({ page }) => {
      await page.emulateMedia({ reducedMotion: "reduce" });
      await open(page);
      await push(page, 3);
      await expect(tray(page)).toBeVisible();
      const durations = await tray(page).evaluate((e) => getComputedStyle(e).transitionDuration.split(",").map((d) => parseFloat(d)));
      for (const d of durations) expect(d).toBeLessThanOrEqual(0.12);
      expect(await tray(page).evaluate((e) => getComputedStyle(e).transform)).toBe("none");
      const after = await page.evaluate(() => {
        document.querySelector<HTMLButtonElement>(".k-toast-tray")!.click();
        return new Promise<number>((r) => requestAnimationFrame(() => r(document.querySelectorAll(".k-toast, .k-toast-gone").length)));
      });
      expect(after).toBe(0);
    });

    test("a card with a detail has its buttons under the text; one without keeps them beside the title", async ({ page }) => {
      await open(page);
      await page.evaluate(async () => {
        const { toast } = await import("/src/ui/Toast.tsx");
        toast.ok("Updated The Worst Map Mod", "And its Kiln settings. Greeneye's own loader is in this package: not needed, Kiln runs Greeneye mods.",
          { ms: 0, actions: [{ label: "Undo", onClick: () => {} }, { label: "Details", onClick: () => {} }] });
        toast.ok("Saved the profile", undefined, { ms: 0, actions: [{ label: "Undo", onClick: () => {} }] });
      });
      const withDetail = page.locator(".k-toast", { hasText: "Updated The Worst Map Mod" });
      const title = (await withDetail.locator(".k-toast-title").boundingBox())!;
      const detail = (await withDetail.locator(".k-toast-detail").boundingBox())!;
      const actions = (await withDetail.locator(".k-toast-actions").boundingBox())!;
      const card = (await withDetail.boundingBox())!;
      expect(actions.y).toBeGreaterThanOrEqual(detail.y + detail.height + 6);   // a row of its own, 8 px under the text
      expect(card.x + card.width - (actions.x + actions.width)).toBeLessThan(60); // right-aligned
      expect(title.width).toBeGreaterThan(card.width - 80);                      // the title has the card's width
      expect(title.height).toBeLessThan(60);                                     // 1-2 lines, not 3-4
      const plain = page.locator(".k-toast", { hasText: "Saved the profile" });
      const pt = (await plain.locator(".k-toast-title").boundingBox())!;
      const pa = (await plain.locator(".k-toast-actions").boundingBox())!;
      expect(pa.x).toBeGreaterThan(pt.x + pt.width - 1);                          // beside the title
      expect(pa.y).toBeLessThan(pt.y + pt.height);
    });

    test("a closed card leaves first, then the cards above close up (FLIP); a new error shakes once", async ({ page }) => {
      await open(page);
      await push(page, 3);
      await settled(page);
      const seen = await page.evaluate(async () => {
        const cards = [...document.querySelectorAll<HTMLElement>(".k-toast")];
        // what is moved, and how (the FLIP is a WAAPI animation on `translate`)
        const moved: { top: boolean; keyframes: string }[] = [];
        const animate = HTMLElement.prototype.animate;
        HTMLElement.prototype.animate = function (this: HTMLElement, k: Keyframe[] | PropertyIndexedKeyframes | null, o?: number | KeyframeAnimationOptions) {
          moved.push({ top: this === cards[0], keyframes: JSON.stringify(k) });
          return animate.call(this, k, o);
        };
        cards[1].querySelector<HTMLButtonElement>(".k-toast-close")!.click();
        await new Promise((r) => requestAnimationFrame(() => r(null)));
        const ghost = document.querySelector<HTMLElement>(".k-toast-gone");
        const leaving = ghost ? getComputedStyle(ghost).animationName : null;
        const stillThere = document.querySelectorAll(".k-toast").length;
        // the top card slides down into the gap once the closed one has gone
        const t0 = performance.now();
        while (document.querySelector(".k-toast-gone") && performance.now() - t0 < 5000) await new Promise((r) => setTimeout(r, 10));
        await new Promise((r) => requestAnimationFrame(() => r(null)));
        HTMLElement.prototype.animate = animate;
        return { leaving, stillThere, flip: moved.some((m) => m.top && m.keyframes.includes("translate")) };
      });
      expect(seen).toEqual({ leaving: "k-toast-out", stillThere: 2, flip: true });
      await expect(page.locator(".k-toast")).toHaveCount(2);
      await page.evaluate(async () => { (await import("/src/ui/Toast.tsx")).toast.error({ code: "io", message: "denied" }, "Could not remove Mod 7"); });
      await expect.poll(() => page.locator(".k-toast-err").evaluate((e) => getComputedStyle(e).animationName)).toContain("k-toast-shake");
    });
  });
}

// (33.12 owner review) Hearth Dusk's stack stands bottom-right, over the loadout: nine notices and the Close all tray
// never cover Play, its menu or the profiles in the left column, at the smallest window and a common large one.
for (const [w, h] of [[1024, 640], [1440, 900]] as const) {
  test(`Hearth Dusk ${w}×${h}: nine notices stand bottom-right, clear of Play, its menu and the profiles`, async ({ page }) => {
    await page.setViewportSize({ width: w, height: h });
    await page.goto("/?look=new#/");
    await page.locator(".k-splash").waitFor({ state: "detached" });
    await expect.poll(() => page.evaluate(() => document.documentElement.dataset.look ?? "classic")).toBe("new");
    await expect(page.locator(".k-d6-play")).toBeVisible({ timeout: 10_000 });
    await page.evaluate(async () => {
      const { toast } = await import("/src/ui/Toast.tsx");
      for (let i = 0; i < 9; i++) toast.info(`Kept folder ${i}`, `mods/Mod-${i}: may still run.`, { ms: 0 });
    });
    const tray = page.locator(".k-toast-tray");
    await expect(tray).toBeVisible();
    await expect.poll(() => tray.evaluate((e) => getComputedStyle(e).transform)).toBe("none");
    await expect(tray.locator(".k-toast-tray-count")).toHaveText("9");
    const dock = (await page.locator(".k-toast-dock").boundingBox())!;
    const t = (await tray.boundingBox())!;
    // bottom-right: 24 px in from the right edge, 20 px up from the foot
    expect(Math.abs(w - (dock.x + dock.width) - 24)).toBeLessThan(1);
    expect(Math.abs(h - (dock.y + dock.height) - 20)).toBeLessThan(1);
    type Box = { x: number; y: number; width: number; height: number };
    const overlaps = (a: Box, b: Box) => a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;
    for (const sel of [".k-d6-play", ".k-d6-launch-more", ".k-d6-profiles"]) {
      const el = page.locator(sel).first();
      await expect(el, sel).toBeVisible();
      const b = (await el.boundingBox())!;
      expect(overlaps(dock, b), `the stack over ${sel}`).toBe(false);
      expect(overlaps(t, b), `the tray over ${sel}`).toBe(false);
    }
  });
}
