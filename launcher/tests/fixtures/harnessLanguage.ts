// The admin pages' harness (src/admin/harness) loads no translation by itself, as a web host brings its own: this
// switches the open page to one of the launcher's languages.
import type { Page } from "@playwright/test";

export async function harnessLanguage(page: Page, tag: string): Promise<void> {
  await page.evaluate(async (tag) => {
    await import("/src/i18n/locales.ts" as string);
    const i18n = (await import("/src/i18n/index.ts" as string)) as { ensureLanguage: (p: string) => Promise<void>; setLanguage: (p: string) => void };
    await i18n.ensureLanguage(tag);
    i18n.setLanguage(tag);
  }, tag);
  await page.waitForFunction((tag) => document.documentElement.lang === tag, tag);
}
