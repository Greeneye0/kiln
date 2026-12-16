import { beforeEach, describe, expect, test } from "bun:test";
import type { UpdateStatus } from "../src/api/commands";
import { loadAnnouncedSuccess, saveAnnouncedSuccess, useUpdateStore } from "../src/api/update";
import {
  ABSORB_RESUME_MAX_MS,
  ABSORB_RESUME_MIN_MS,
  computeFlightVector,
  decideOfferAbsorb,
  isMeasurableRect,
  resumeHoldDelayMs,
  revealUpdateOffer,
  useUpdateAbsorbStore,
} from "../src/shell/updateAbsorb";

function makeStatus(overrides: Partial<UpdateStatus> = {}): UpdateStatus {
  return {
    phase: "available",
    channel: "dev",
    current: "0.2.0-dev.42",
    auto: true,
    page: "https://frostdev.io/kiln",
    checked: null,
    available: {
      version: "0.2.0-dev.43",
      notes: null,
      date: null,
      source: "frostdev.io",
      page: "https://frostdev.io/kiln",
      runtime: null,
    },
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

describe("updateAbsorb pure geometry", () => {
  test("isMeasurableRect accepts only positive finite rects", () => {
    expect(isMeasurableRect({ left: 10, top: 20, width: 300, height: 100 })).toBe(true);
    expect(isMeasurableRect(null)).toBe(false);
    expect(isMeasurableRect(undefined)).toBe(false);
    expect(isMeasurableRect({ left: 0, top: 0, width: 0, height: 26 })).toBe(false);
    expect(isMeasurableRect({ left: 0, top: 0, width: 80, height: 0 })).toBe(false);
    expect(isMeasurableRect({ left: 0, top: 0, width: -10, height: 26 })).toBe(false);
    expect(isMeasurableRect({ left: Number.NaN, top: 0, width: 80, height: 26 })).toBe(false);
    expect(isMeasurableRect({ left: 0, top: Number.POSITIVE_INFINITY, width: 80, height: 26 })).toBe(false);
  });

  test("computeFlightVector computes centre-to-centre delta, swirl direction and gentle arc", () => {
    const from = { left: 700, top: 64, width: 300, height: 100 }; // centre (850, 114)
    const to = { left: 1120, top: 78, width: 80, height: 26 }; // centre (1160, 91)
    const v = computeFlightVector(from, to);
    expect(v).not.toBeNull();
    expect(v!.dx).toBe(310);
    expect(v!.dy).toBe(-23);
    expect(v!.spinDeg).toBeGreaterThan(100);
    expect(v!.spinDeg).toBeLessThanOrEqual(165);
    // Horizontal flight curves gently downward before sweeping into the button.
    expect(v!.arcY).toBeGreaterThan(0);
    expect(v!.distance).toBeGreaterThan(300);
  });

  test("computeFlightVector flips spin direction for leftward flights and clamps tiny hops", () => {
    const leftward = computeFlightVector(
      { left: 900, top: 80, width: 300, height: 100 },
      { left: 400, top: 90, width: 80, height: 26 },
    );
    expect(leftward).not.toBeNull();
    expect(leftward!.dx).toBeLessThan(0);
    expect(leftward!.spinDeg).toBeLessThan(0);

    const overlap = computeFlightVector(
      { left: 100, top: 100, width: 100, height: 50 },
      { left: 120, top: 112, width: 60, height: 26 },
    );
    expect(overlap).not.toBeNull();
    expect(overlap!.dx).toBe(0);
    expect(overlap!.dy).toBe(0);
    expect(overlap!.arcX).toBe(0);
    expect(overlap!.arcY).toBe(0);
    expect(Math.abs(overlap!.spinDeg)).toBe(90);
  });

  test("computeFlightVector returns null when either rect cannot be measured", () => {
    const valid = { left: 100, top: 80, width: 300, height: 100 };
    expect(computeFlightVector(valid, { left: 0, top: 0, width: 0, height: 0 })).toBeNull();
    expect(computeFlightVector({ left: 0, top: 0, width: 0, height: 100 }, valid)).toBeNull();
    expect(computeFlightVector(null, valid)).toBeNull();
  });

  test("resumeHoldDelayMs clamps remaining hold time cleanly", () => {
    expect(resumeHoldDelayMs(100)).toBe(ABSORB_RESUME_MIN_MS);
    expect(resumeHoldDelayMs(620)).toBe(620);
    expect(resumeHoldDelayMs(1800)).toBe(ABSORB_RESUME_MAX_MS);
    expect(resumeHoldDelayMs(Number.NaN)).toBe(ABSORB_RESUME_MIN_MS);
  });
});

describe("decideOfferAbsorb policy", () => {
  const base = {
    isOffer: true,
    version: "0.2.0-dev.43",
    open: true,
    manualOpen: false,
    stripVisible: true,
    reducedMotion: false,
    absorbedVersions: new Set<string>(),
  };

  test("schedules flight on first offer with visible strip and normal motion", () => {
    expect(decideOfferAbsorb(base)).toBe("schedule-flight");
  });

  test("suppresses toast immediately under reduced motion when strip is visible", () => {
    expect(decideOfferAbsorb({ ...base, reducedMotion: true })).toBe("suppress-reduced");
  });

  test("keeps toast closed once that offer version is already absorbed, but allows a newer version", () => {
    const absorbed = new Set(["0.2.0-dev.43"]);
    expect(decideOfferAbsorb({ ...base, absorbedVersions: absorbed })).toBe("already-absorbed");
    expect(decideOfferAbsorb({ ...base, version: "0.2.0-dev.44", absorbedVersions: absorbed })).toBe("schedule-flight");
  });

  test("keeps today's toast when strip is hidden/absent, phase is not offer, or user opened manually", () => {
    expect(decideOfferAbsorb({ ...base, stripVisible: false })).toBe("keep-toast");
    expect(decideOfferAbsorb({ ...base, stripVisible: false, reducedMotion: true })).toBe("keep-toast");
    expect(decideOfferAbsorb({ ...base, isOffer: false })).toBe("keep-toast");
    expect(decideOfferAbsorb({ ...base, manualOpen: true })).toBe("keep-toast");
    expect(decideOfferAbsorb({ ...base, open: false })).toBe("keep-toast");
  });
});

describe("useUpdateAbsorbStore and revealUpdateOffer", () => {
  beforeEach(() => {
    useUpdateAbsorbStore.getState().reset();
    useUpdateStore.setState({ status: null, readyStrip: null, restart: null, open: false, openMode: "auto", shown: [] });
  });

  const success = (to: string) => makeStatus({
    phase: "upToDate", available: null,
    justUpdated: { from: "0.2.0-dev.42", to, at: "2026-12-15T01:00:00Z", source: "frostdev.io", notes: null },
  });

  test("ready follows only a matching visible strip and preserves manual details and Later", () => {
    const state = useUpdateStore.getState;
    const { setStatus, setOpen, syncReady } = state();
    const ready = (version: string) => makeStatus({
      phase: "ready", available: null, ready: { version, source: "frostdev.io", installed: true },
    });
    setStatus(makeStatus({ phase: "downloading" }));
    setOpen(true);
    setStatus(ready("43"));
    expect(state().open).toBe(false);
    useUpdateStore.setState({ readyStrip: "42" });
    syncReady();
    expect(state().open).toBe(true);
    useUpdateStore.setState({ readyStrip: "43" });
    syncReady();
    expect(state().open).toBe(false);
    setOpen(true);
    setStatus(ready("43"));
    syncReady();
    expect(state().open).toBe(true);
    expect(state().openMode).toBe("manual");
    setOpen(false);
    useUpdateStore.setState({ readyStrip: null });
    setStatus(ready("43"));
    syncReady();
    expect(state().open).toBe(false);
    setStatus({ ...ready("44"), switching: "beta" });
    syncReady();
    expect(state().open).toBe(false);
    setStatus(ready("44"));
    syncReady();
    expect(state().open).toBe(true);
    expect(state().openMode).toBe("auto");
  });

  test("success closes the ready card before paint and repeated status keeps the user's choice", () => {
    const state = useUpdateStore.getState;
    const { setStatus, announceSuccess, setOpen } = state();
    setStatus(makeStatus({ phase: "ready", ready: { version: "43", source: "frostdev.io", installed: true } }));
    expect(state().open).toBe(false);
    setOpen(true, "manual");
    setStatus(success("43"));
    expect(state().open).toBe(false);
    announceSuccess("43", "strip");
    announceSuccess("43", "fallback");
    expect(state().open).toBe(false);
    setOpen(true, "manual");
    setStatus(success("43"));
    announceSuccess("43", "strip");
    expect(state().open).toBe(true);
    setStatus(makeStatus({ phase: "upToDate", available: null }));
    expect(state().open).toBe(false);
    setStatus(success("43"));
    announceSuccess("43", "fallback");
    expect(state().open).toBe(false);
  });

  test("a late strip replaces only its own automatic fallback and a new update gets its own notice", () => {
    const state = useUpdateStore.getState;
    const { setStatus, announceSuccess } = state();
    setStatus(success("43"));
    announceSuccess("43", "fallback");
    expect(state().open).toBe(true);
    announceSuccess("44", "strip");
    expect(state().open).toBe(true);
    announceSuccess("43", "strip");
    announceSuccess("43", "fallback");
    expect(state().open).toBe(false);
    setStatus(success("44"));
    announceSuccess("44", "fallback");
    expect(state().open).toBe(true);
    expect(state().openMode).toBe("auto");
    expect(state().shown).toEqual(["updated:43", "updated:44"]);
  });

  test("loadAnnouncedSuccess and saveAnnouncedSuccess persist only updated keys and handle corrupt or throwing storage", () => {
    const map = new Map<string, string>();
    const store = {
      getItem: (k: string) => map.get(k) ?? null,
      setItem: (k: string, v: string) => { map.set(k, v); },
    };
    saveAnnouncedSuccess(store, ["available:43", "ready:43", "updated:42", "updated:43", "updated:42"]);
    expect(loadAnnouncedSuccess(store)).toEqual(["updated:42", "updated:43"]);

    map.set("kiln.update.announced", "{not-json");
    expect(loadAnnouncedSuccess(store)).toEqual([]);

    map.set("kiln.update.announced", JSON.stringify(["available:43", 42, null, "updated:44", "updated:44"]));
    expect(loadAnnouncedSuccess(store)).toEqual(["updated:44"]);

    const broken = {
      getItem: () => { throw new Error("denied"); },
      setItem: () => { throw new Error("quota"); },
    };
    expect(() => saveAnnouncedSuccess(broken, ["updated:45"])).not.toThrow();
    expect(loadAnnouncedSuccess(broken)).toEqual([]);
    expect(loadAnnouncedSuccess(null)).toEqual([]);
  });

  test("closing before ack preserves a queued available offer waiting behind justUpdated", () => {
    const state = useUpdateStore.getState;
    const { setStatus, announceSuccess, setOpen } = state();
    setStatus(success("42"));
    announceSuccess("42", "strip");
    setOpen(true, "manual");
    const queued = makeStatus({
      phase: "available",
      available: { version: "43", notes: null, date: null, source: "frostdev.io", page: "https://frostdev.io/kiln", runtime: null },
      justUpdated: { from: "41", to: "42", at: "2026-12-15T01:00:00Z", source: "frostdev.io", notes: null },
    });
    setStatus(queued);
    expect(state().open).toBe(true);
    setOpen(false);
    setStatus({ ...queued, justUpdated: null });
    expect(state().open).toBe(true);
    expect(state().openMode).toBe("auto");
    expect(state().shown).toContain("available:43");
  });

  test("markAbsorbed and clearPulse manage absorbed state and sequence-guarded pulse", () => {
    const store = useUpdateAbsorbStore.getState();
    store.markAbsorbed("0.2.0-dev.43", { pulse: true });
    let s = useUpdateAbsorbStore.getState();
    expect(s.absorbedVersions.has("0.2.0-dev.43")).toBe(true);
    expect(s.pulsingVersion).toBe("0.2.0-dev.43");
    const firstSeq = s.pulseSeq;

    // A second pulse bumps pulseSeq; an older clearPulse timer must not clobber the newer pulse.
    store.triggerPulse("0.2.0-dev.43");
    s = useUpdateAbsorbStore.getState();
    expect(s.pulseSeq).toBe(firstSeq + 1);
    store.clearPulse("0.2.0-dev.43", firstSeq);
    expect(useUpdateAbsorbStore.getState().pulsingVersion).toBe("0.2.0-dev.43");

    store.clearPulse("0.2.0-dev.43", s.pulseSeq);
    expect(useUpdateAbsorbStore.getState().pulsingVersion).toBeNull();
    expect(useUpdateAbsorbStore.getState().absorbedVersions.has("0.2.0-dev.43")).toBe(true);
  });

  test("revealUpdateOffer opens non-offers manually and opens offers in auto mode when no strip is registered", () => {
    revealUpdateOffer(makeStatus({ phase: "ready", available: null, ready: { version: "0.2.0-dev.43", source: "frostdev.io", installed: true } }));
    expect(useUpdateStore.getState().open).toBe(true);
    expect(useUpdateStore.getState().openMode).toBe("manual");

    useUpdateStore.setState({ open: false, openMode: "auto" });
    revealUpdateOffer(makeStatus());
    expect(useUpdateStore.getState().open).toBe(true);
    expect(useUpdateStore.getState().openMode).toBe("auto");
  });

  test("useUpdateStore.setStatus preserves manual mode when an open offer starts downloading and fails back to available", () => {
    const avail = makeStatus();
    useUpdateStore.getState().setStatus(avail);
    expect(useUpdateStore.getState().open).toBe(true);
    expect(useUpdateStore.getState().openMode).toBe("auto");

    useUpdateStore.getState().setStatus({ ...avail, phase: "downloading" });
    expect(useUpdateStore.getState().open).toBe(true);
    expect(useUpdateStore.getState().openMode).toBe("manual");

    useUpdateStore.getState().setStatus({ ...avail, phase: "available" });
    expect(useUpdateStore.getState().open).toBe(true);
    expect(useUpdateStore.getState().openMode).toBe("manual");
  });
});
