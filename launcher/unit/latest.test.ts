// Answers that come back out of order (src/ui/latest.ts): only the newest request's answer is used, and a change that makes
// every request still out stale (an edited address, a typed key) drops them without a request of its own.
import { expect, test } from "bun:test";
import { inbox, latest } from "../src/ui/latest";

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

test("an inbox: an entry is worked on by one read, and entries don't wait for each other", () => {
  const box = inbox();
  const first = box.read();
  expect(box.waits("big", first)).toBe(true);
  box.begin("big");
  const second = box.read();                      // another link arrives while the big one downloads
  expect(box.waits("big", second)).toBe(false);
  expect(box.waits("small", second)).toBe(true);  // and starts at once
  box.begin("small");
  box.end("small");
  expect(box.waits("small", first)).toBe(false);  // the first read's list is older than the end of it
});

test("an inbox: a read from before an entry's end leaves it alone, a later one may try it again", () => {
  const box = inbox();
  const early = box.read();
  const other = box.read();
  box.begin("link");
  box.end("link");                                // refused: it stays in the inbox
  expect(box.waits("link", early)).toBe(false);
  expect(box.waits("link", other)).toBe(false);
  expect(box.waits("link", box.read())).toBe(true);  // signed in meanwhile, and another link came
});
