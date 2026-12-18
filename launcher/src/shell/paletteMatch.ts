// Command Palette matching (HTR O4 / plan §2.6): accent- and case-insensitive (NFKD, marks dropped, the player's
// locale for case), word-initial and in-order (subsequence) hits on the title, CJK by plain substring only, and the
// title ranges that matched so the palette can mark them.

/** A [start, end) range in the ORIGINAL title. */
export type HitRange = [number, number];

export interface Folded {
  /** The folded text: NFKD, combining marks dropped, lower case in the player's locale. */
  text: string;
  /** For each folded UTF-16 unit, the original [start, end) it came from. */
  from: HitRange[];
}

const MARKS = /\p{M}/gu;
const CJK = /[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}\p{Script=Hangul}]/u;
const WORDISH = /[\p{L}\p{N}]/u;

/** Folds `s` one code point at a time, so every folded unit still knows where it came from in `s`. */
export function fold(s: string): Folded {
  let text = "";
  const from: HitRange[] = [];
  let at = 0;
  for (const cp of s) {
    const end = at + cp.length;
    const f = cp.normalize("NFKD").replace(MARKS, "").toLocaleLowerCase();
    for (let i = 0; i < f.length; i++) from.push([at, end]);
    text += f;
    at = end;
  }
  return { text, from };
}

/** Just the folded text (for haystacks, where no ranges are needed). */
export const foldText = (s: string): string => s.normalize("NFKD").replace(MARKS, "").toLocaleLowerCase();

/** The query's words, folded. */
export function queryTokens(query: string): string[] {
  return foldText(query.trim()).split(/\s+/).filter(Boolean);
}

export const isCjk = (s: string): boolean => CJK.test(s);

/** Folded indexes where a word starts: the first unit, and every letter/digit after something that is not one,
 *  or a lower-to-upper case change in the original (camelCase). CJK characters each start a word. */
function wordStarts(f: Folded, original: string): number[] {
  const out: number[] = [];
  for (let i = 0; i < f.text.length; i++) {
    const ch = f.text[i];
    if (!WORDISH.test(ch)) continue;
    if (i === 0 || !WORDISH.test(f.text[i - 1]) || isCjk(ch)) { out.push(i); continue; }
    const [s] = f.from[i];
    const [ps] = f.from[i - 1];
    if (s !== ps) {
      const prev = original.slice(ps, s);
      const cur = original.slice(s, f.from[i][1]);
      if (/\p{Ll}/u.test(prev) && /\p{Lu}/u.test(cur)) out.push(i);
    }
  }
  return out;
}

interface TokenHit { score: number; at: number[] }

/** One token against the folded title: the best of exact, prefix, word-initial, substring, initials and
 *  subsequence; the folded indexes it covers. CJK tokens match by substring only. */
function matchToken(tok: string, f: Folded, starts: number[]): TokenHit | null {
  const hay = f.text;
  const span = (i: number) => Array.from({ length: tok.length }, (_, k) => i + k);
  if (hay === tok) return { score: 120, at: span(0) };
  if (hay.startsWith(tok)) return { score: 90, at: span(0) };
  const startSet = new Set(starts);
  let sub = -1;
  for (let i = hay.indexOf(tok); i >= 0; i = hay.indexOf(tok, i + 1)) {
    if (startSet.has(i)) return { score: 70, at: span(i) };
    if (sub < 0) sub = i;
  }
  if (sub >= 0) return { score: 50, at: span(sub) };
  if (isCjk(tok) || tok.length < 2) return null;
  // initials: "cfu" = Check for updates
  {
    const at: number[] = [];
    let w = 0;
    for (const ch of tok) {
      while (w < starts.length && hay[starts[w]] !== ch) w++;
      if (w >= starts.length) break;
      at.push(starts[w++]);
    }
    if (at.length === tok.length) return { score: 45, at };
  }
  // subsequence: every letter in order; fewer gaps score higher
  const at: number[] = [];
  let i = 0;
  for (const ch of tok) {
    while (i < hay.length && hay[i] !== ch) i++;
    if (i >= hay.length) return null;
    at.push(i++);
  }
  const gaps = at.reduce((n, x, k) => n + (k && x !== at[k - 1] + 1 ? 1 : 0), 0);
  return { score: Math.max(10, 30 - gaps * 4), at };
}

/** Folded indexes to merged, sorted ranges in the original. */
function toRanges(f: Folded, at: Iterable<number>): HitRange[] {
  const raw = [...new Set(at)].sort((a, b) => a - b).map((i) => f.from[i]).filter(Boolean);
  const out: HitRange[] = [];
  for (const [s, e] of raw) {
    const last = out[out.length - 1];
    if (last && s <= last[1]) last[1] = Math.max(last[1], e);
    else out.push([s, e]);
  }
  return out;
}

export interface PaletteHit { score: number; ranges: HitRange[] }

/** Scores `title` (plus the extra words in `hay`) against the query tokens; null when any token is missing.
 *  An empty token list matches with score 1 and no ranges. */
export function matchTitle(title: string, hay: string, tokens: string[]): PaletteHit | null {
  if (!tokens.length) return { score: 1, ranges: [] };
  const f = fold(title);
  const starts = wordStarts(f, title);
  const rest = foldText(hay);
  let score = 0;
  const at: number[] = [];
  for (const tok of tokens) {
    const hit = matchToken(tok, f, starts);
    if (hit) { score += hit.score; at.push(...hit.at); continue; }
    if (rest.includes(tok)) { score += 15; continue; }
    return null;
  }
  return { score, ranges: toRanges(f, at) };
}

/** `text` cut into plain and hit parts, in order. */
export function splitHits(text: string, ranges: HitRange[]): { text: string; hit: boolean }[] {
  const out: { text: string; hit: boolean }[] = [];
  let at = 0;
  for (const [s, e] of ranges) {
    if (s > at) out.push({ text: text.slice(at, s), hit: false });
    if (e > s) out.push({ text: text.slice(s, e), hit: true });
    at = Math.max(at, e);
  }
  if (at < text.length) out.push({ text: text.slice(at), hit: false });
  return out;
}
