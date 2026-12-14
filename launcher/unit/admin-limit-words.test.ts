// The admin pages never print the no-limit ceiling (src/admin/limits.ts): since acccdfea6 (12-05, no Kiln-side limits on
// trusted creature and storage requests) teams, locked objects, raid groups and a group's lines are Int32 counts, so
// the headers say the count alone ("3 teams"), not "3 of 2147483647 teams" or "Up to 2147483647 lines"; a real limit
// (places: 128) keeps "{n} of {max}".
import { afterEach, expect, test } from "bun:test";
import { readFileSync, readdirSync } from "node:fs";
import { LIMITS as CREATURES } from "../src/admin/api/creatures-admin";
import { LIMITS as PROTECT } from "../src/admin/api/protect-admin";
import { NO_LIMIT, isRealLimit, limitWords } from "../src/admin/limits";
import { problemText } from "../src/admin/pages/AdminSpawnersPage";
import { setLanguage, setUserLocales, t } from "../src/i18n";

const locales = new URL("../src/i18n/", import.meta.url);
const localeFile = (tag: string) => JSON.parse(readFileSync(new URL(`${tag}.json`, locales), "utf8"));

// a language as a data-folder file (setUserLocales), so no other test file meets it as a built-in one
afterEach(() => { setUserLocales([]); setLanguage("en"); });

const teams = (n: number, max: number) => limitWords(max, (m) => t("admin.teams.sub", { n, max: m }), () => t("admin.teams.subCount", { count: n }));
const locks = (n: number, max: number) => limitWords(max, (m) => t("admin.bases.locksSub", { n, max: m }), () => t("admin.bases.locksCount", { count: n }));
const groups = (n: number, max: number) => limitWords(max, (m) => t("admin.raids.groupsSub", { n, max: m }), () => t("admin.raids.groupsCount", { count: n }));
const lines = (max: number) => limitWords(max, (m) => t("admin.raids.groupFormSub", { max: m }), () => undefined);

test("a real limit is a finite number below Int32's largest; the ceiling, Float64's largest and none are not", () => {
  expect(NO_LIMIT).toBe(2 ** 31 - 1);
  for (const max of [0, 1, 64, 128, NO_LIMIT - 1]) expect(isRealLimit(max)).toBe(true);
  for (const max of [NO_LIMIT, Number.MAX_VALUE, Infinity, Number.NaN, null, undefined]) expect(isRealLimit(max)).toBe(false);
  expect(limitWords(128, (m) => `of ${m}`, () => "alone")).toBe("of 128");
  expect(limitWords(NO_LIMIT, (m) => `of ${m}`, () => "alone")).toBe("alone");
});

test("the counts with no Kiln-side limit sit at the ceiling; places keep their real limit", () => {
  for (const max of [PROTECT.teams, PROTECT.objects, CREATURES.groups, CREATURES.groupLines, CREATURES.raids, CREATURES.spawners,
    CREATURES.everyMinutes.max, CREATURES.summonCount.max, CREATURES.count.max, CREATURES.radius.max]) expect(isRealLimit(max)).toBe(false);
  expect(isRealLimit(CREATURES.places)).toBe(true);
  expect(isRealLimit(PROTECT.members)).toBe(true);
});

test("English: the headers say the count alone at the ceiling and keep 'of {max}' under a real limit", () => {
  expect(teams(3, PROTECT.teams)).toBe("3 teams. Teams own bases and locks, and decide who can hit whom when PvP is on.");
  expect(teams(1, PROTECT.teams)).toStartWith("1 team. ");
  expect(teams(3, 32)).toStartWith("3 of 32 teams. ");
  expect(locks(12, PROTECT.objects)).toBe("12 locked objects. Found again after a restart by what they are and where they stand.");
  expect(locks(1, PROTECT.objects)).toStartWith("1 locked object. ");
  expect(locks(2, 256)).toStartWith("2 of 256. ");
  expect(groups(12, CREATURES.groups)).toBe("12 enemy groups for raids");
  expect(groups(1, CREATURES.groups)).toBe("1 enemy group for raids");
  expect(groups(0, CREATURES.groups)).toBe("0 enemy groups for raids");
  expect(groups(3, 32)).toBe("3 of 32 · enemy groups for raids");
  expect(lines(CREATURES.groupLines)).toBeUndefined();
  expect(lines(16)).toBe("Up to 16 lines");
  expect(t("admin.spawners.placesSub", { n: 5, max: CREATURES.places })).toBe("5 of 128 · named spots for spawners, raids and teleports");
});

test("a count's check reads '1 or more' at the ceiling and 'a to b' under a real limit", () => {
  expect(problemText({ field: "count", ...CREATURES.count })).toBe("Count: 1 or more");
  expect(problemText({ field: "radius", ...CREATURES.radius })).toBe("Radius: 0 or more");
  expect(problemText({ field: "count", min: 1, max: 20 })).toBe("Count: 1 to 20");
});

test("Polish and Russian pick their plural forms for the count alone", () => {
  setUserLocales([{ tag: "pl", file: localeFile("pl") }, { tag: "ru", file: localeFile("ru") }]);
  setLanguage("pl");
  expect(teams(1, PROTECT.teams)).toStartWith("1 drużyna. ");
  expect(teams(3, PROTECT.teams)).toStartWith("3 drużyny. ");
  expect(teams(5, PROTECT.teams)).toStartWith("5 drużyn. ");
  expect(groups(22, CREATURES.groups)).toBe("22 grupy wrogów do najazdów");
  setLanguage("ru");
  expect(teams(21, PROTECT.teams)).toStartWith("21 команда. ");
  expect(locks(3, PROTECT.objects)).toStartWith("3 запертых объекта. ");
  expect(groups(5, CREATURES.groups)).toBe("5 групп врагов для набегов");
});

for (const file of readdirSync(locales).filter((f) => f.endsWith(".json"))) {
  test(`${file}: the count-alone and 'or more' texts are there, with no {max}`, () => {
    const { admin } = JSON.parse(readFileSync(new URL(file, locales), "utf8"));
    const texts = [admin.raids.groupsCount, admin.teams.subCount, admin.bases.locksCount];
    for (const forms of texts) {
      expect(forms.other).toContain("{count}");
      for (const text of Object.values(forms) as string[]) expect(text).not.toContain("{max}");
    }
    expect(admin.raids.everyHintMin).toContain("{min}");
    expect(admin.raids.everyHintMin).not.toContain("{max}");
    expect(typeof admin.spawn.countMin).toBe("string");
    expect(admin.spawn.countMin).not.toContain("{max}");
  });
}

test("the pages word every ceiling through limitWords", () => {
  const page = (name: string) => readFileSync(new URL(`../src/admin/pages/${name}.tsx`, import.meta.url), "utf8");
  const raids = page("AdminRaidsPage");
  expect(raids).toContain('limitWords(LIMITS.groups, (max) => t("admin.raids.groupsSub"');
  expect(raids).toContain('limitWords(LIMITS.groupLines, (max) => t("admin.raids.groupFormSub"');
  expect(raids).toContain('limitWords(LIMITS.everyMinutes.max, (max) => t("admin.raids.everyHint"');
  expect(page("AdminTeamsPage")).toContain('limitWords(LIMITS.teams, (max) => t("admin.teams.sub"');
  expect(page("AdminBasesPage")).toContain('limitWords(LIMITS.objects, (max) => t("admin.bases.locksSub"');
  expect(page("AdminSpawnPage")).toContain('limitWords(LIMITS.summonCount.max, (max) => t("admin.spawn.countRange"');
  // no page hands a LIMITS ceiling to a text as {max} outside limitWords
  for (const name of ["AdminRaidsPage", "AdminTeamsPage", "AdminBasesPage", "AdminSpawnPage", "AdminSpawnersPage", "AdminCreaturesPage"])
    expect(page(name)).not.toMatch(/max: LIMITS\.(teams|objects|groups|groupLines|raids|spawners|everyMinutes\.max|summonCount\.max|count\.max)\b/);
});
