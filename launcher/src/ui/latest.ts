// Requests that overlap. latest(): answers that come back out of order. Each request takes a ticket and only the newest
// ticket's answer is used; drop() makes every request still out stale without asking again (the address it was for was
// edited, the text it completes was typed on). Keep one per kind of request, for example with useRef(latest()).current.
// oneAtATime(): a job that must not run twice at once.
export type Latest = {
  /** A new request: its ticket, and every older one is stale from now on. */
  take(): number;
  /** Every request still out is stale; the next take() counts again. */
  drop(): void;
  /** The answer to `ticket` is still wanted. */
  is(ticket: number): boolean;
};

export function latest(): Latest {
  let newest = 0;
  return {
    take: () => ++newest,
    drop: () => { ++newest; },
    is: (ticket) => ticket === newest,
  };
}

/** `run` one at a time: a call while it runs makes it run once more after it, however many calls came meanwhile (an inbox
 *  read again for every event, for example); such a call's promise settles when that later run ends. An error ends the
 *  runs and reaches the callers. */
export function oneAtATime(run: () => Promise<void>): () => Promise<void> {
  let running: Promise<void> | null = null;
  let again = false;
  const loop = async () => {
    try {
      do { again = false; await run(); } while (again);
    } finally { running = null; }
  };
  return () => {
    if (running) { again = true; return running; }
    running = loop();
    return running;
  };
}
