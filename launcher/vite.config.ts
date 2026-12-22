// Kiln Launcher frontend. Dev server on 1420; Tauri loads it in dev.
import { defineConfig, type Plugin } from "vite";
import react from "@vitejs/plugin-react";
import { fileURLToPath } from "node:url";

// the dev server keeps the browser mock in the page (src/api/mockLoad.dev.ts); a build loads it on first use
const mockInPage: Plugin = {
  name: "kiln-mock-in-page",
  apply: "serve",
  enforce: "pre",
  resolveId(id, importer) {
    return id === "./mockLoad" && importer?.replaceAll("\\", "/").endsWith("/src/api/commands.ts") ? fileURLToPath(new URL("./src/api/mockLoad.dev.ts", import.meta.url)) : null;
  },
};

// The Nexus Mods build installs no mod updates (tools/launcher/build-*.sh --nexus sets KILN_NEXUS_BUILD=1): its front
// end takes the stand-ins of src/modInstall and carries none of that part's words. tools/release/lib/release.py
// (`frontend`) checks what was built.
const file = (path: string) => fileURLToPath(new URL(path, import.meta.url));
const nexusBuild: Plugin = {
  name: "kiln-nexus-build",
  enforce: "pre",
  resolveId(id, importer) {
    if (!importer || importer.replaceAll("\\", "/").includes("/src/modInstall/")) return null;
    if (/^\.{1,2}(\/\.\.)*\/modInstall$/.test(id)) return file("./src/modInstall/off.tsx");
    return /\/modInstall\/mock$/.test(id) ? file("./src/modInstall/mockOff.ts") : null;
  },
  transform(code, id) {
    if (!/\/src\/i18n\/[^/]+\.json$/.test(id.replaceAll("\\", "/"))) return null;
    const words = JSON.parse(code) as Record<string, unknown>;
    delete words.modInstall;
    return { code: JSON.stringify(words), map: null };
  },
};

export default defineConfig({
  plugins: [react(), mockInPage, ...(process.env.KILN_NEXUS_BUILD === "1" ? [nexusBuild] : [])],
  clearScreen: false,
  server: {
    port: 1420,
    strictPort: true,
    // the mock layer imports examples from ../schema
    fs: { allow: [".."] },
    watch: { ignored: ["**/src-tauri/**"] },
  },
  envPrefix: ["VITE_", "TAURI_ENV_"],
  // pre-bundle what lazy routes import (the save editor), so a first visit does not trigger a dep re-optimization
  optimizeDeps: { include: ["buffer", "hash-wasm", "@tauri-apps/plugin-dialog", "@tauri-apps/api/webview", "three", "three/addons/loaders/GLTFLoader.js"] },
  build: {
    target: "es2022",
    // Keep production Tauri frontendDist lean by default; set KILN_SOURCEMAP=1 when debugging prod bundles.
    sourcemap: process.env.KILN_SOURCEMAP === "1",
    // the save editor chunk (lazy) carries its item/skill data (~2.3 MB)
    chunkSizeWarningLimit: 2600,
  },
});
