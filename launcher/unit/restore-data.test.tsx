import { expect, test } from "bun:test";
import React from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { IsRestoringProvider, QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { hasUnprovenRecovery, RestoreDataOffer } from "../src/components/RestoreDataOffer";
import type { DataRestoreMoved, DataRestorePlan } from "../src/api/commands";

const files = [{ from: "enshrouded_055.dat", size: 7, sha256: "a".repeat(64) }];
const reviewed = { fingerprint: "reviewed", files };
const saved = { folder: "kiln/eml/displaced/restore-123", files };

async function render(plan: DataRestorePlan | null, latest: DataRestoreMoved | null = null, checking = false) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, retryOnMount: checking } } });
  const key = ["eml_data_plan", "test"];
  if (plan) client.setQueryData(key, plan);
  else await expect(client.fetchQuery({
    queryKey: key, queryFn: async () => { throw new Error("No unproven recovery state."); },
  })).rejects.toThrow("No unproven recovery state.");
  client.setQueryData(["eml_data_latest", "test"], latest);
  client.setQueryData(["engine_status", "test"], []);
  // Static rendering cannot finish a refetch. Hydrate without retrying a refused plan for
  // the settled case. A normal mount must instead hide cached results during the new check.
  return renderToStaticMarkup(<QueryClientProvider client={client}>
    <IsRestoringProvider value={!checking}>
      <RestoreDataOffer gameId="test" onMoving={() => {}} />
    </IsRestoringProvider>
  </QueryClientProvider>);
}

test("a fresh check hides the previous restore and undo actions until it settles", async () => {
  for (const latest of [null, saved]) {
    const html = await render(reviewed, latest, true);
    expect(html).toContain('role="status"');
    expect(html).not.toContain("<button");
    expect(html).not.toContain("enshrouded_055.dat");
  }
});

test("restore action needs a file plan", async () => {
  expect(await render(null)).toBe("");
  expect(await render(reviewed)).toContain("Restore the game&#x27;s data");
});

test("a saved move offers undo and names each file after reopening", async () => {
  const html = await render(null, saved);
  expect(html).toContain("Undo move");
  expect(html).toContain("enshrouded_055.dat");
  expect(html).toContain("fresh backup");
});

test("only explicit writer evidence offers recovery guidance", () => {
  expect(hasUnprovenRecovery({ reason: "unproven extra files" })).toBe(false);
  expect(hasUnprovenRecovery({ recovery: { unproven: false } })).toBe(false);
  expect(hasUnprovenRecovery({ recovery: { unproven: true } })).toBe(true);
});
