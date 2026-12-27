// Answers that come back out of order (src/ui/latest.ts): only the newest request's answer is used, and a change that makes
// every request still out stale (an edited address, a typed key) drops them without a request of its own.
import { expect, test } from "bun:test";
import { latest, oneAtATime } from "../src/ui/latest";

test("only the newest request's answer counts, however the answers arrive", () => {
  const asked = latest();
  const a = asked.take();
  const b = asked.take();
  expect(asked.is(a)).toBe(false);  // A's late answer, after B was asked
  expect(asked.is(b)).toBe(true);
  expect(asked.is(b)).toBe(true);   // asking again changes nothing
});

test("a change drops the requests still out, and the next request counts again", () => {
  const asked = latest();
  const a = asked.take();
  asked.drop();                      // the address was edited while A was out
  expect(asked.is(a)).toBe(false);
  const b = asked.take();
  expect(asked.is(b)).toBe(true);
  expect(asked.is(a)).toBe(false);
});

test("two of them don't share their count", () => {
  const one = latest(), two = latest();
  const a = one.take();
  two.take();
  two.take();
  expect(one.is(a)).toBe(true);
});

const tick = () => new Promise((r) => setTimeout(r, 0));

test("one at a time: calls while it runs make it run once more after, never two at once", async () => {
  let active = 0, most = 0, runs = 0;
  let release = () => {};
  const go = oneAtATime(async () => {
    runs++; active++; most = Math.max(most, active);
    await new Promise<void>((r) => (release = r));
    active--;
  });
  const a = go(), b = go(), c = go();
  expect(runs).toBe(1);
  release(); await tick();
  expect(runs).toBe(2);  // once more, for b and c together
  release(); await Promise.all([a, b, c]);
  expect(runs).toBe(2);
  expect(most).toBe(1);
  const d = go();        // idle again: a new call runs at once
  expect(runs).toBe(3);
  release(); await d;
});
