// Requests that overlap. latest(): answers that come back out of order. Each request takes a ticket and only the newest
// ticket's answer is used; drop() makes every request still out stale without asking again (the address it was for was
// edited, the text it completes was typed on). Keep one per kind of request, for example with useRef(latest()).current.
// inbox(): a list that is read again while its entries are worked on.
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

/** The entries of an inbox (links that wait) that is read for every event, so reads overlap: each entry is worked on by one
 *  read, and one that ended is not tried again by a read that began before its end (its list is older than that). Entries
 *  don't wait for each other: a small download starts while a big one still runs. */
export function inbox() {
  const busy = new Set<string>();
  const ended = new Map<string, number>();
  let clock = 0;
  return {
    /** A read begins: call it before asking for the list. */
    read: () => ++clock,
    /** Entry `id` of that read's list is still to be worked on. */
    waits: (id: string, read: number) => !busy.has(id) && (ended.get(id) ?? 0) < read,
    begin: (id: string) => { busy.add(id); },
    end: (id: string) => { busy.delete(id); ended.set(id, ++clock); },
  };
}
