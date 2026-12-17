// Registers lazy loaders for every locale file beside en.json (src/i18n/<tag>.json, docs/kiln/translating.md): a
// translation is one file dropped in here, code-split by Vite and fetched only when selected so startup never bundles
// or flattens all 11 locale tables up front. Imported once by main.tsx (unit tests register tables themselves).
import { registerLocaleLoader } from "./index";

const files = import.meta.glob<{ default: unknown }>("./*.json");
for (const [path, load] of Object.entries(files)) {
  const tag = path.slice(2, -".json".length);
  if (tag !== "en" && /^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$/.test(tag)) registerLocaleLoader(tag, load);
}
