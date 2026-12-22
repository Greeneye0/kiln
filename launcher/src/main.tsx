// Entry.
// first: the webview's own right-click menu is gone before anything else loads
import "./ui/webviewMenuGuard";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { createHashRouter, RouterProvider } from "react-router-dom";
import App from "./App";
import { ContextMenus } from "./ui/ContextMenus";
import { isTauri, loadMock } from "./api/commands";
// the admin pages talk to Kiln.Admin through the launcher's backend (Tauri commands); the hub gets that transport here
import "./api/adminTauri";
import { UiModeGate } from "./deck/mode";
import { SnapshotGate } from "./shell/SnapshotGate";
import { DataFolderGate } from "./shell/DataFolderGate";
import { CrucibleUpdateHost } from "./shell/CrucibleUpdate";
import { DatapackHost } from "./shell/DatapackHost";
import { ModLinkHost } from "./shell/ModLinkHost";
import { ModUpdateHost } from "./modInstall";
import { Started } from "./shell/started";
import { installCloseGuard } from "./shell/closeGuard";
import { setLanguage, ensureLanguage } from "./i18n/index";
import "./i18n/locales";
import { LanguageSync, storedLanguage } from "./i18n/LanguageSync";
import { syncInitialLook } from "./shell/newLook";
import "./theme/base.css";
import "./theme/festive.css";
import "./theme/newLook.css";
import "./theme/newLook-toasts.css";
import "./theme/newLook-nav.css";
import "./theme/newLook-motion.css";
import "./theme/newLook-eggs.css";

// Disable TanStack's own focus refetch so useRefetchOnFocus() (hooks.ts) owns the throttled 5s focus refresh without
// triggering a duplicate burst of IPC calls on every window activation.
const queryClient = new QueryClient({
  defaultOptions: { queries: { refetchOnWindowFocus: false } },
});

// a plain browser (development, the Playwright tests): the mock answers every command, so it is there before the first
// render, as when it was part of the bundle (the desktop app never loads it)
if (!isTauri()) await loadMock();

// Sync the persisted opt-in look before first paint so there is no flash between Classic and New Look.
syncInitialLook();

// the language the last start chose, before the first render (only its chunk loads; settings load later: LanguageSync)
const initialLang = storedLanguage();
await ensureLanguage(initialLang);
setLanguage(initialLang);

// closing the window while work would be lost asks first (the desktop app only: shell/closeGuard.ts)
installCloseGuard();

// a data router (one splat route; App's own <Routes> under it) for its navigation blocker: a page with unsaved work asks
// before any way out (shell/leaveGuard.tsx)
const router = createHashRouter([{
  path: "*",
  element: (
    // a data folder that cannot be used: only its dialog, before either UI (shell/DataFolderGate.tsx)
    <DataFolderGate>
      <SnapshotGate><LanguageSync /><UiModeGate>
        <App />
        <DatapackHost />
        <ModLinkHost />
        <CrucibleUpdateHost />
        <ModUpdateHost />
      </UiModeGate></SnapshotGate>
    </DataFolderGate>
  ),
}]);

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    {/* tells the backend the first screen is up (shell/started.ts): the Linux launcher's render watchdog */}
    <Started />
    <QueryClientProvider client={queryClient}>
      <ContextMenus />
      <RouterProvider router={router} />
    </QueryClientProvider>
  </StrictMode>,
);
