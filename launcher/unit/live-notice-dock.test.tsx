import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, test } from "bun:test";
import { createRef } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { AppInfo, Distribution, LauncherSettings, StatusFeedSnapshot, UpdateStatus } from "../src/api/commands";
import { qk } from "../src/api/hooks";
import { emptyStatusFeed } from "../src/api/mockStatusFeed";
import { filterAnnouncements, partitionAnnouncements, resolveUpdateStrip } from "../src/api/statusFeed";
import { setLanguage } from "../src/i18n";
import { LiveNoticeDock, LiveNoticeDockView, syncNoticeHeight } from "../src/shell/LiveNoticeDock";

function makeInfo(distribution: Distribution, version = "0.2.0-dev.32.32"): AppInfo {
  return {
    version,
    kiln: version,
    platform: "linux",
    arch: "x86_64",
    dataDir: "/tmp/kiln-test",
    commit: "abcdef0",
    mock: true,
    distribution,
  };
}

function makeSettings(updateCheck = true): LauncherSettings {
  return {
    language: "en",
    updateCheck,
    updateChannel: "dev",
    firstRunSeen: true,
    desktopNotifications: true,
    trayOnClose: false,
  };
}

function makeUpdate(overrides: Partial<UpdateStatus> = {}): UpdateStatus {
  return {
    phase: "idle",
    channel: "dev",
    current: "0.2.0-dev.32.32",
    auto: true,
    page: "https://frostdev.io/kiln/download",
    checked: null,
    available: null,
    progress: null,
    ready: null,
    justUpdated: null,
    error: null,
    failures: [],
    skipped: null,
    install: { kind: "appimage", inPlace: true, reason: null },
    ...overrides,
  };
}

const noop = () => {};

describe("LiveNoticeDock rendering", () => {
  beforeEach(() => setLanguage("en"));
  afterEach(() => setLanguage("en"));

  test("renders nothing when feed and update are idle", () => {
    const qc = new QueryClient();
    qc.setQueryData(qk.appInfo, makeInfo("direct"));
    qc.setQueryData(qk.settings, makeSettings(true));
    const html = renderToStaticMarkup(
      <QueryClientProvider client={qc}>
        <LiveNoticeDock rootRef={createRef()} />
      </QueryClientProvider>,
    );
    expect(html).not.toContain("live-notice-dock");
  });

  test("Nexus build renders read-only NEW VERSION ON NEXUS strip, max 1+1 cap, +N more popover, and omits unsafe links", () => {
    const now = Date.now();
    const starts = new Date(now - 60_000).toISOString();
    const expires = new Date(now + 600_000).toISOString();
    const snap: StatusFeedSnapshot = {
      feed: {
        ...emptyStatusFeed(),
        latest: {
          stable: null,
          dev: { version: "0.2.0-dev.32.40", summary: "Pack fixes" },
          beta: null,
        },
        announcements: [
          {
            id: "warn-1",
            severity: "warning",
            title: "Patch notice",
            body: "Packs rebuilding.",
            actionLabel: "Open Unsafe",
            actionUrl: "javascript:alert(1)",
            channels: ["dev"],
            distributions: ["nexus"],
            dismissible: true,
            startsAt: starts,
            expiresAt: expires,
          },
          {
            id: "crit-1",
            severity: "critical",
            title: "Server maintenance",
            body: "Back shortly.",
            actionLabel: "Status",
            actionUrl: "https://frostdev.io/kiln",
            channels: ["dev"],
            distributions: ["nexus"],
            dismissible: false,
            startsAt: starts,
            expiresAt: expires,
          },
        ],
      },
      effectiveChannel: "dev",
      distribution: "nexus",
      checking: false,
    };

    const updateStrip = resolveUpdateStrip({
      distribution: "nexus",
      update: null,
      updateCheckEnabled: true,
      manualChecked: false,
      statusFeed: snap,
      currentVersion: "0.2.0-dev.32.32",
      effectiveChannel: "dev",
      dismissedDirectKey: null,
      dismissedNexusVersion: null,
    });
    const sorted = filterAnnouncements(snap.feed.announcements, {
      nowMs: now,
      channel: "dev",
      distribution: "nexus",
      version: "0.2.0-dev.32.32",
      dismissedIds: new Set(),
    });
    const { primary, overflow } = partitionAnnouncements(sorted);

    const htmlClosed = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={updateStrip}
        primaryAnn={primary}
        extraAnns={overflow}
        moreOpen={false}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );

    expect(htmlClosed).toContain("NEW VERSION ON NEXUS");
    expect(htmlClosed).toContain("Open Nexus Mods");
    expect(htmlClosed).not.toContain("Update &amp; Restart");
    expect(htmlClosed).toContain("Server maintenance");
    expect(htmlClosed).toContain("+1 more notice");
    expect(htmlClosed).not.toContain("Patch notice");
    expect(htmlClosed).toContain("Status");
    expect(htmlClosed).not.toContain("Open Unsafe");

    const htmlOpen = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={updateStrip}
        primaryAnn={primary}
        extraAnns={overflow}
        moreOpen={true}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );
    expect(htmlOpen).toContain("live-notice-popover");
    expect(htmlOpen).toContain("Patch notice");
    expect(htmlOpen).not.toContain("Open Unsafe");

    // Non-dismissible primary and overflow announcements omit Dismiss buttons in both places.
    const pinnedHtml = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={null}
        primaryAnn={{ ...sorted[0], dismissible: false }}
        extraAnns={[{ ...sorted[1], dismissible: false }]}
        moreOpen={true}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );
    expect(pinnedHtml).not.toContain('aria-label="Dismiss"');
  });

  test("syncNoticeHeight updates --k-notice-h when occupied and resets cleanly to 0px when empty", () => {
    const vars = new Map<string, string>();
    const root = {
      style: {
        setProperty: (k: string, v: string) => vars.set(k, v),
      },
    };
    const dock = { getBoundingClientRect: () => ({ height: 42 }) };
    expect(syncNoticeHeight(root, dock, true)).toBe("48px");
    expect(vars.get("--k-notice-h")).toBe("48px");

    expect(syncNoticeHeight(root, dock, false)).toBe("0px");
    expect(vars.get("--k-notice-h")).toBe("0px");
  });

  test("the direct success strip identifies its update even with automatic checks off", () => {
    const strip = resolveUpdateStrip({
      distribution: "direct",
      update: makeUpdate({
        phase: "upToDate",
        justUpdated: { from: "0.2.0-dev.32.31", to: "0.2.0-dev.32.32", at: "2026-12-15T01:00:00Z", source: "frostdev.io", notes: null },
      }),
      updateCheckEnabled: false,
      manualChecked: false,
      statusFeed: null,
      currentVersion: "0.2.0-dev.32.32",
      effectiveChannel: "dev",
      dismissedDirectKey: null,
      dismissedNexusVersion: null,
    });
    const html = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={strip} primaryAnn={null} extraAnns={[]} moreOpen={false} notesModal={null} busyAction={null}
        onInstall={noop} onRestart={noop} onLater={noop} onAck={noop} onOpenNotes={noop}
        onDismissNexus={noop} onToggleMore={noop} onCloseMore={noop} onDismissAnnouncement={noop}
      />,
    );
    expect(html).toContain('data-updated-version="0.2.0-dev.32.32"');
    expect(html).toContain("Updated to Kiln 0.2.0-dev.32.32");
    expect(html).toContain(">OK</button>");
  });

  test("Direct build renders available and ready states without marking them as updated", () => {
    const availStrip = resolveUpdateStrip({
      distribution: "direct",
      update: makeUpdate({
        phase: "available",
        available: {
          version: "0.2.0-dev.32.45",
          notes: "Faster startup.",
          date: null,
          source: "frostdev.io",
          page: "https://frostdev.io/kiln",
          runtime: null,
        },
      }),
      updateCheckEnabled: true,
      manualChecked: false,
      statusFeed: null,
      currentVersion: "0.2.0-dev.32.32",
      effectiveChannel: "dev",
      dismissedDirectKey: null,
      dismissedNexusVersion: null,
    });
    const availHtml = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={availStrip}
        primaryAnn={null}
        extraAnns={[]}
        moreOpen={false}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );
    expect(availHtml).toContain("UPDATE AVAILABLE");
    expect(availHtml).not.toContain("data-updated-version");
    expect(availHtml).toContain("v0.2.0-dev.32.45");
    expect(availHtml).toContain("Release notes");
    expect(availHtml).toContain("Update");

    const readyStrip = resolveUpdateStrip({
      distribution: "direct",
      update: makeUpdate({
        phase: "ready",
        ready: { version: "0.2.0-dev.32.45", source: "frostdev.io", installed: true },
      }),
      updateCheckEnabled: false,
      manualChecked: false,
      statusFeed: null,
      currentVersion: "0.2.0-dev.32.32",
      effectiveChannel: "dev",
      dismissedDirectKey: null,
      dismissedNexusVersion: null,
    });
    const readyHtml = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={readyStrip}
        primaryAnn={null}
        extraAnns={[]}
        moreOpen={false}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );
    expect(readyHtml).toContain("UPDATE READY");
    expect(readyHtml).not.toContain("data-updated-version");
    expect(readyHtml).toContain("Update &amp; Restart");
    expect(readyHtml).toContain("Later");
  });

  test("Direct available strip marks its Update button when absorbed and pulsing", () => {
    const availStrip = resolveUpdateStrip({
      distribution: "direct",
      update: makeUpdate({
        phase: "available",
        available: {
          version: "0.2.0-dev.32.45",
          notes: null,
          date: null,
          source: "frostdev.io",
          page: "https://frostdev.io/kiln",
          runtime: null,
        },
      }),
      updateCheckEnabled: true,
      manualChecked: false,
      statusFeed: null,
      currentVersion: "0.2.0-dev.32.32",
      effectiveChannel: "dev",
      dismissedDirectKey: null,
      dismissedNexusVersion: null,
    });
    const html = renderToStaticMarkup(
      <LiveNoticeDockView
        updateStrip={availStrip}
        updateAbsorbed={true}
        updatePulsing={true}
        primaryAnn={null}
        extraAnns={[]}
        moreOpen={false}
        notesModal={null}
        busyAction={null}
        onInstall={noop}
        onRestart={noop}
        onLater={noop}
        onAck={noop}
        onOpenNotes={noop}
        onDismissNexus={noop}
        onToggleMore={noop}
        onCloseMore={noop}
        onDismissAnnouncement={noop}
      />,
    );
    expect(html).toContain('data-testid="live-update-action"');
    expect(html).toContain('data-update-absorbed="true"');
    expect(html).toContain('data-absorb-pulse="true"');
    expect(html).toContain("is-absorbed");
    expect(html).toContain("is-absorb-pulse");
  });
});
