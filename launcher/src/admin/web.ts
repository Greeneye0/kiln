// @kiln/admin-ui: the launcher's admin pages for hosts outside the Tauri app (Kilnwarden). The same pages, hooks
// and hub as the launcher's server pages; KAP/1 reaches Kiln.Admin through the transport the host configures, here the
// WebSocket one (KAP/1 frames as JSON over a signed-in socket). Docs: docs/kiln/launcher/admin-pages.md, "The
// @kiln/admin-ui package"; the socket's protocol: admin-protocol.md section 12.
//
//   import { configureAdmin, createWebSocketTransport, AdminRoutes, ConfirmHost, Toaster } from "@kiln/admin-ui";
//   import "@kiln/admin-ui/style.css";
//   configureAdmin({ transport: createWebSocketTransport({ url: (id) => `wss://${location.host}/kap/${id}` }) });
//   <QueryClientProvider client={qc}><HashRouter><AdminRoutes serverId="this" /><ConfirmHost /><Toaster /></HashRouter></QueryClientProvider>
//
// Nothing reachable from here imports Tauri, the launcher's command layer or its mock
// (unit-tests/admin-ui-package.test.ts). Built by `bun run build:admin-ui` (launcher/) into packages/admin-ui/dist, where
// the package's package.json is (none here: the launcher's `import("./admin")` must stay this folder's index.tsx).
import "../theme/base.css";

// the pages: all of them as routes, or one by one
export { AdminRoutes, ADMIN_PAGES, ConfirmHost, MapPickHost, adminBase } from "./index";
export { default as AdminPlayersPage } from "./pages/AdminPlayersPage";
export { default as AdminMapPage } from "./pages/AdminMapPage";
export { default as AdminZonesPage } from "./pages/AdminZonesPage";
export { default as AdminItemsPage } from "./pages/AdminItemsPage";
export { default as AdminSpawnPage } from "./pages/AdminSpawnPage";
export { default as AdminWorldPage } from "./pages/AdminWorldPage";
export { default as AdminCombatPage } from "./pages/AdminCombatPage";
export { default as AdminCreaturesPage } from "./pages/AdminCreaturesPage";
export { default as AdminGameDataPage } from "./pages/AdminGameDataPage";
export { default as AdminPermissionsPage } from "./pages/AdminPermissionsPage";
export { default as AdminContentPage } from "./pages/AdminContentPage";
export { default as AdminSavesPage } from "./pages/AdminSavesPage";
export { default as AdminCrashesPage } from "./pages/AdminCrashesPage";
export { default as AdminConfigsPage } from "./pages/AdminConfigsPage";
// Kilnwarden only (catalog.ts): the launcher's own host does not list or route these
export { default as AdminSpawnersPage } from "./pages/AdminSpawnersPage";
export { default as AdminRaidsPage } from "./pages/AdminRaidsPage";
export { default as AdminTeamsPage } from "./pages/AdminTeamsPage";
export { default as AdminBasesPage } from "./pages/AdminBasesPage";
export { OfflineNote } from "./ConnectionBar";
export { assetsRoot, hostIsKilnwarden, hostHasFeature, hostAllowsOp, hostAllowsTopic, pageListed, useHostOp, KILNWARDEN_ONLY_OPS, KILNWARDEN_ONLY_PAGES, KILNWARDEN_ONLY_TOPICS } from "./catalog";
export type { KilnwardenFeature } from "./catalog";
// the art the open Map page draws (0.2.0-dev.33.18): a host's own "no map art" notice hides once it is the hosted art
export { useMapArtShown } from "./map/artSource";
export type { MapArtSource } from "./map/artSource";
// Kilnwarden's deck-out: server stats and the combat tally (src/admin/api/stats-admin.ts; the launcher's own host never shows them)
export { STATS_ADMIN_OPS, STATS_ADMIN_TOPICS, dealt, killsPerDeath, statsOps, tallyRows, tallyTotals, useKapTopic, useMetricsTopic, useStatsOps, useTallyTopic } from "./api/stats-admin";
// the creature admin (places, spawners, groups, raids) and the protection admin (teams, PvP, bases, protected objects):
// typed calls, limits and the lists Kilnwarden's KapPolicy and navigation follow; `Problem`, `LIMITS` and the like stay
// in their modules (they share names)
export { CREATURES_ADMIN_OPS, CREATURES_ADMIN_PAGES, CREATURES_ADMIN_TOPICS, creaturesAdmin, useCreaturesAdmin, useAdminTopic } from "./api/creatures-admin";
export type * as CreaturesAdminTypes from "./api/creatures-admin";
export { PROTECT_ADMIN_OPS, PROTECT_ADMIN_PAGES, PROTECT_SENSITIVE_OPS, protectAdmin, setProtectFeaturesShown, useProtectAdmin, useProtectFeatures } from "./api/protect-admin";
export type * as ProtectAdminTypes from "./api/protect-admin";
export { POWERS_ADMIN_OPS, ITEM_EDITS_ADMIN_OPS, PROGRESSION_RULES_ADMIN_OPS } from "./catalog";

// the hub, its hooks, the KAP types, the transport seam and the typed newer ops
export * from "../api/admin";
// KAP/1 over a WebSocket
export { createWebSocketTransport, opBudgetS } from "../api/adminWs";
export type { WebSocketAdminTransport, WebSocketClass, WebSocketLike, WebSocketTransportOptions } from "../api/adminWs";
// op result shapes
export type * from "./types";
export { isKilnError, toKilnError } from "../api/shared";
export type { ErrorCode, Json, KilnError, ServerId } from "../api/shared";

// what the host renders once (toasts; confirm dialogs: ConfirmHost above) and the texts' languages
export { Toaster, toast } from "../ui/Toast";
export { currentLanguage, languages, registerLocale, setLanguage, t, useT } from "../i18n";
