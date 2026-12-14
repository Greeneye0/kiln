// How the admin pages word a count's limit. Since acccdfea6 (12-05, the owner's rule: no Kiln-side limits on trusted
// creature and storage requests) most `LIMITS.*` of api/creatures-admin.ts and api/protect-admin.ts are no admin quota but
// the server's Int32 field or collection count (radius and spread: Float64's largest). Such a number is no limit a player
// meets, so a page never prints it: "3 teams", not "3 of 2147483647 teams", and no "Up to 2147483647 lines". A real,
// finite limit still reads "{n} of {max}" ("5 of 128 · named spots").

/** Int32's largest: the ceiling of a count with no Kiln-side limit (the server's int fields and collection counts). */
export const NO_LIMIT = 2 ** 31 - 1;

/** True when `max` is a limit a player can meet: a finite number below the no-limit ceiling. */
export function isRealLimit(max: number | null | undefined): max is number {
  return typeof max === "number" && Number.isFinite(max) && max < NO_LIMIT;
}

/** The words for a limit: `limited(max)` under a real one ("3 of 128 places", "Up to 16 lines", "15 to 1440 minutes"),
 *  else `unlimited()` (the count alone, "0 or more minutes", or nothing). */
export function limitWords<T>(max: number | null | undefined, limited: (max: number) => T, unlimited: () => T): T {
  return isRealLimit(max) ? limited(max) : unlimited();
}
