import { afterEach, beforeEach, expect, test } from "bun:test";
import { crashLine } from "../src/community/crash";
import { ago, clockTime, eventTime } from "../src/community/state";
import { setLanguage, setUserLocales } from "../src/i18n";

const now = Date.parse("2026-11-18T12:00:00Z");
const at = (seconds: number) => new Date(now - seconds * 1000).toISOString();
const ranges = [
  [25 * 60, -25, "minute", "25 minutes ago"],
  [3600, -1, "hour", "1 hour ago"],
  [26 * 3600, -26, "hour", "26 hours ago"],
  [2 * 86400, -2, "day", "2 days ago"],
] as const;

beforeEach(() => setLanguage("en"));
afterEach(() => {
  setUserLocales([]);
  setLanguage("en");
});

test("English keeps the five rough ranges, with Intl's singular-hour wording", () => {
  expect(ago(at(30), now)).toBe("just now");
  for (const [seconds, , , english] of ranges) expect(ago(at(seconds), now)).toBe(english);
});

test.each([
  [-60, "just now"],
  [0, "just now"],
  [89.999, "just now"],
  [90, "2 minutes ago"],
  [149.999, "2 minutes ago"],
  [150, "3 minutes ago"],
  [3569.999, "59 minutes ago"],
  [3570, "1 hour ago"],
  [5369.999, "1 hour ago"],
  [5370, "2 hours ago"],
  [127769.999, "35 hours ago"],
  [127770, "2 days ago"],
  [214169.999, "2 days ago"],
  [214170, "3 days ago"],
] as const)("keeps the original thresholds and rounding at %s seconds", (seconds, expected) => {
  expect(ago(at(seconds), now)).toBe(expected);
});

test.each(["de", "ja"])("uses Intl in the current %s UI locale", (locale) => {
  setUserLocales([{ tag: locale, file: {} }]);
  setLanguage(locale);
  const relative = new Intl.RelativeTimeFormat(locale, { numeric: "auto" });
  for (const [seconds, value, unit, english] of ranges) {
    expect(ago(at(seconds), now)).toBe(relative.format(value, unit));
    expect(ago(at(seconds), now)).not.toBe(english);
  }
  // An untranslated just-now key falls back to the launcher's English table.
  expect(ago(at(30), now)).toBe("just now");
  setLanguage("en");
  expect(ago(at(25 * 60), now)).toBe("25 minutes ago");
});

test.each([
  ["de", "gerade eben"],
  ["ja", "たった今"],
])("uses the %s translation of just now", (locale, justNow) => {
  setUserLocales([{ tag: locale, file: { common: { time: { justNow } } } }]);
  setLanguage(locale);
  expect(ago(at(30), now)).toBe(justNow);
});

test.each(["en", "de", "ja"])("keeps the invalid-ISO fallback in %s rather than throwing", (locale) => {
  setUserLocales([{ tag: locale, file: {} }]);
  setLanguage(locale);
  expect(ago("not an ISO date", now)).toBe("NaN days ago");
  expect(ago("", now)).toBe("NaN days ago");
});

test.each([
  ["de", /^Samstag, 21\. November, \d{1,2}:\d{2}$/],
  ["ja", /^11月21日土曜日, \d{1,2}:\d{2}$/],
] as const)("an event's day and the clock times are in the shown language (%s), not the system's", (locale, event) => {
  setUserLocales([{ tag: locale, file: {} }]);
  setLanguage(locale);
  // 12:30 UTC: the same day in nearly every time zone
  const iso = "2026-11-21T12:30:00Z", at = Date.parse(iso);
  expect(eventTime(iso)).toMatch(event);
  expect(clockTime(iso)).toMatch(/^\d{2}:\d{2}$/);
  expect(crashLine({ gameId: "g", startedAt: at - 60_000, closedAt: at, report: "x" })).toStartWith(`It closed at ${clockTime(iso)},`);
});
