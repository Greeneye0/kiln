// (0.2.0-dev.33.12, HTR O1) "Close all" for a stack of toasts (ui/Toast.tsx): the tray's threshold, what a Close all
// closes (every card shown when it was asked, folds with all their notices), that it runs each notice's `onClosed` the
// way its close button does (top first) and never a card's own buttons (Undo, Details), and that a card pushed after
// it stays. Also: a "not needed" note several adds share is said once, in the newest card; warnings stay put.
import { afterEach, beforeEach, expect, test } from "bun:test";
import { setLanguage } from "../src/i18n";
import { CLOSE_ALL_FROM, closableIds, closeAllStagger, closeAllToasts, noticeCount, toast, useToasts, type ToastItem } from "../src/ui/Toast";

const reset = () => useToasts.setState({ items: [], closedAll: null });
beforeEach(() => { setLanguage("en"); reset(); });
afterEach(reset);

test("the tray comes out from three cards on, a fold counting as one card", () => {
  expect(CLOSE_ALL_FROM).toBe(3);
  const fold = { id: 1, folded: [{ id: 2 }, { id: 3 }, { id: 4 }] } as unknown as ToastItem;
  const one = { id: 5 } as ToastItem;
  // cards: what the threshold counts; notices: what the count pill and "Closed N notices" say
  expect(closableIds([fold, one])).toEqual([1, 5]);
  expect(noticeCount([fold, one])).toBe(4);
  expect(noticeCount([])).toBe(0);
});

test("closableIds is every card shown, in stack order (top first), errors and short-lived ones too", () => {
  toast.info("Kept 1", "first", { ms: 0 });
  toast.error({ code: "io", message: "denied" }, "Could not remove A");
  toast.ok("Saved"); // short-lived
  const items = useToasts.getState().items;
  expect(closableIds(items)).toEqual(items.map((i) => i.id));
  expect(items.map((i) => i.kind)).toEqual(["info", "err", "ok"]);
});

test("closeAll runs every closed notice's onClosed in order, a fold's too, and never a card's buttons", () => {
  const ran: string[] = [];
  const undo: string[] = [];
  // ten persistent notices: the oldest fold into one "earlier notices" card (8 cards at most)
  for (let i = 0; i < 10; i++)
    toast.info(`Notice ${i}`, `detail ${i}`, { ms: 0, onClosed: () => ran.push(`n${i}`), actions: [{ label: "Undo", onClick: () => undo.push(`n${i}`) }] });
  const before = useToasts.getState().items;
  expect(before.length).toBe(8);
  expect(before[0].folded?.length).toBe(3);
  const ids = closableIds(before);
  const closed = useToasts.getState().closeAll(ids);
  expect(closed).toBe(10);
  expect(useToasts.getState().items).toEqual([]);
  expect(ran).toEqual(Array.from({ length: 10 }, (_, i) => `n${i}`));
  expect(undo).toEqual([]);
  expect(useToasts.getState().closedAll).toEqual({ count: 10, seq: 1 });
});

test("a card pushed after the Close all was asked stays; ids already gone do nothing", () => {
  const ran: number[] = [];
  for (let i = 0; i < 3; i++) toast.info(`Kept ${i}`, undefined, { ms: 0, onClosed: () => ran.push(i) });
  const ids = closableIds(useToasts.getState().items); // taken at the click
  toast.info("Came later", undefined, { ms: 0, onClosed: () => ran.push(99) });
  expect(useToasts.getState().closeAll(ids)).toBe(3);
  expect(useToasts.getState().items.map((i) => i.title)).toEqual(["Came later"]);
  expect(ran).toEqual([0, 1, 2]);
  // again with the same (gone) ids: nothing closes, nothing runs, nothing is announced again
  expect(useToasts.getState().closeAll(ids)).toBe(0);
  expect(ran).toEqual([0, 1, 2]);
  expect(useToasts.getState().closedAll?.seq).toBe(1);
});

test("closeAllToasts closes what is shown now (the palette's and the Deck's way in)", () => {
  toast.info("A", undefined, { ms: 0 });
  toast.info("B", undefined, { ms: 0 });
  expect(closeAllToasts()).toBe(2);
  expect(useToasts.getState().items).toEqual([]);
  expect(closeAllToasts()).toBe(0);
});

test("the cards of a Close all leave top first, 28 ms apart, all started within 196 ms", () => {
  expect(closeAllStagger(1)).toBe(0);
  expect(closeAllStagger(3)).toBe(28);
  expect(closeAllStagger(8)).toBe(28);
  // 8 cards: the last starts at 196 ms and is gone at 356 ms; the tray goes back in with it (≤ 520 ms in all)
  expect(7 * closeAllStagger(8) + 160 + 180).toBeLessThanOrEqual(536);
  expect(11 * closeAllStagger(12)).toBeLessThanOrEqual(196.0001);
});

test("a shared note is said once, in the newest card; a warning stays with its own card", () => {
  const note = "Greeneye's own loader is in this package: not needed, Kiln runs Greeneye mods.";
  const warn = "Removed 2 old versions from your Library. Undo cannot restore them.";
  toast.ok("Updated Quick Deposit", `And its Kiln settings. ${warn} ${note}`, { ms: 0, shared: [note] });
  toast.ok("Updated The Worst Map Mod", `And its Kiln settings. ${note}`, { ms: 0, shared: [note] });
  const [first, second] = useToasts.getState().items;
  expect(first.detail).toBe(`And its Kiln settings. ${warn}`);
  expect(first.shared).toBeUndefined();
  expect(second.detail).toBe(`And its Kiln settings. ${note}`);
  // a card whose whole detail was the note keeps no empty detail
  toast.ok("Updated Radiance", note, { ms: 0, shared: [note] });
  toast.ok("Updated Deshrouded", note, { ms: 0, shared: [note] });
  const items = useToasts.getState().items;
  expect(items.find((i) => i.title === "Updated Radiance")?.detail).toBeUndefined();
  expect(items.find((i) => i.title === "Updated Deshrouded")?.detail).toBe(note);
  // a note not marked shared is never taken
  toast.ok("Plain", note, { ms: 0 });
  toast.ok("Later", note, { ms: 0, shared: [note] });
  expect(useToasts.getState().items.find((i) => i.title === "Plain")?.detail).toBe(note);
});
