// Answers that come back out of order. Each request takes a ticket and only the newest ticket's answer is used; drop() makes
// every request still out stale without asking again (the address it was for was edited, the text it completes was typed
// on). Keep one per kind of request, for example with useRef(latest()).current.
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
