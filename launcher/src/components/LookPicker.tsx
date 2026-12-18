// (0.2.0-dev.33.12) Settings > General > Look, and the Deck's Settings: the launcher's two looks as two cards to pick from
// (owner rule: a visual picker, not a switch). Each card shows a small drawing of its look (inline SVG, nothing to load,
// the same in every language). Radio semantics: one is checked; on the desktop the arrow keys move and pick (WAI-ARIA
// radio group, one tab stop); on the Deck the D-pad moves between both cards (deck/focus.ts needs both focusable) and
// A picks. Picking saves an explicit choice (shell/newLook.ts setNewLook).
import { useQueryClient } from "@tanstack/react-query";
import { useRef, type KeyboardEvent } from "react";
import { useSettings } from "../api/hooks";
import { useT } from "../i18n";
import { setNewLook, useNewLook } from "../shell/newLook";

type LookId = "dusk" | "classic";
const LOOKS: readonly LookId[] = ["dusk", "classic"];

/** A 240×150 drawing of Hearth Dusk: the capsule header, the hearth card with its arch and Play, the loadout list. */
function DuskArt() {
  return (
    <svg className="k-look-art" viewBox="0 0 240 150" aria-hidden="true" focusable="false">
      <rect width="240" height="150" fill="#0f0d0c" />
      <rect width="240" height="20" fill="#171310" />
      <path d="M0 20h240" stroke="#3a2f28" />
      <path d="M14 6l4 4-4 4-4-4z" fill="#ffcb70" />
      <rect x="22" y="7.5" width="16" height="5" rx="2" fill="#f8eee2" opacity=".85" />
      <rect x="78" y="5" width="84" height="10" rx="5" fill="#1d1815" stroke="#4a3b31" strokeWidth=".8" />
      <rect x="81" y="7" width="20" height="6" rx="3" fill="#69391f" />
      <rect x="105" y="9" width="12" height="2" rx="1" fill="#d3c6bb" />
      <rect x="121" y="9" width="12" height="2" rx="1" fill="#d3c6bb" />
      <rect x="137" y="9" width="12" height="2" rx="1" fill="#d3c6bb" />
      <rect x="208" y="6" width="22" height="8" rx="2.5" fill="#8a3311" stroke="#e0a86a" strokeWidth=".6" />
      <rect x="10" y="28" width="88" height="114" rx="8" fill="#211b17" stroke="#4a3b31" strokeWidth=".8" />
      <path d="M22 104V68a32 32 0 0 1 64 0v36" fill="#140f0c" stroke="#7a5a45" strokeWidth="1.5" />
      <path d="M30 104V70a24 24 0 0 1 48 0v34" fill="url(#k-look-dusk-glow)" />
      <path d="M54 58l7 9-7 8-7-8z" fill="#ffc06a" />
      <rect x="18" y="110" width="58" height="12" rx="3" fill="#8a3311" stroke="#e0a86a" strokeWidth=".7" />
      <rect x="40" y="115" width="14" height="2" rx="1" fill="#fff7eb" opacity=".9" />
      <rect x="79" y="110" width="12" height="12" rx="3" fill="#2a221d" stroke="#5a4537" strokeWidth=".8" />
      <rect x="18" y="128" width="72" height="1" fill="#3a2f28" />
      <rect x="18" y="133" width="40" height="3" rx="1.5" fill="#c2b1a4" />
      <rect x="106" y="28" width="124" height="114" rx="8" fill="#1c1714" stroke="#4a3b31" strokeWidth=".8" />
      <rect x="116" y="36" width="50" height="5" rx="2" fill="#f8eee2" opacity=".9" />
      {[50, 66, 82, 98, 114, 130].map((y, i) => (
        <g key={y}>
          <circle cx="122" cy={y + 4} r="4.5" fill={i % 3 === 2 ? "#2a231f" : "#5a2d16"} stroke={i % 3 === 2 ? "#5a4c42" : "#ff9a4e"} strokeWidth=".9" />
          <rect x="131" y={y + 1} width={58 - (i % 2) * 14} height="3" rx="1.5" fill="#e9dccf" opacity={i % 3 === 2 ? .5 : .9} />
          <rect x="131" y={y + 6} width={36 - (i % 3) * 6} height="2" rx="1" fill="#9d8c7f" />
        </g>
      ))}
      <defs>
        <radialGradient id="k-look-dusk-glow" cx=".5" cy="1" r=".9">
          <stop stopColor="#ffb148" />
          <stop offset=".35" stopColor="#d9480f" stopOpacity=".7" />
          <stop offset="1" stopColor="#3a1608" stopOpacity=".1" />
        </radialGradient>
      </defs>
    </svg>
  );
}

/** A 240×150 drawing of Classic Hearth: the lockup and underlined tabs, the great fire door in the middle. */
function ClassicArt() {
  return (
    <svg className="k-look-art" viewBox="0 0 240 150" aria-hidden="true" focusable="false">
      <rect width="240" height="150" fill="#080504" />
      <rect width="240" height="20" fill="#120b08" />
      <path d="M0 20h240" stroke="#3b2418" />
      <rect x="10" y="6" width="26" height="8" rx="1.5" fill="#f5e9db" opacity=".85" />
      {[64, 92, 120, 148].map((x, i) => (
        <rect key={x} x={x} y="8.5" width="20" height="3" rx="1" fill={i === 0 ? "#ffb26b" : "#ab9682"} />
      ))}
      <rect x="64" y="15" width="20" height="1.6" fill="#ff6a1a" />
      <path d="M70 146V78a50 50 0 0 1 100 0v68" fill="#120a06" stroke="#5c3b28" strokeWidth="3" />
      <path d="M80 146V80a40 40 0 0 1 80 0v66" fill="url(#k-look-classic-fire)" />
      <path d="M104 146c-6-18 6-26 10-40 4 12 14 18 8 34 8-6 12-14 10-24 10 12 10 22 4 30z" fill="#ffcf76" opacity=".85" />
      <rect x="95" y="122" width="50" height="13" rx="2" fill="#ff6a1a" />
      <rect x="106" y="127" width="28" height="3" rx="1.5" fill="#2a0f04" />
      <rect x="12" y="40" width="40" height="3" rx="1.5" fill="#ab9682" />
      <rect x="12" y="48" width="30" height="3" rx="1.5" fill="#7d6a5a" />
      <rect x="188" y="40" width="40" height="3" rx="1.5" fill="#ab9682" />
      <rect x="198" y="48" width="30" height="3" rx="1.5" fill="#7d6a5a" />
      <defs>
        <radialGradient id="k-look-classic-fire" cx=".5" cy="1" r=".95">
          <stop stopColor="#ffd27a" />
          <stop offset=".3" stopColor="#ff6a1a" />
          <stop offset=".7" stopColor="#8f2a08" stopOpacity=".7" />
          <stop offset="1" stopColor="#2a0c04" stopOpacity=".4" />
        </radialGradient>
      </defs>
    </svg>
  );
}

export interface LookPickerProps {
  /** "deck": both cards are D-pad stops with an A hint (deck/focus.ts); "desktop": one tab stop, arrows pick. */
  variant?: "desktop" | "deck";
  id?: string;
}

/** Hearth Dusk or Classic Hearth, as two cards. */
export function LookPicker({ variant = "desktop", id }: LookPickerProps) {
  const t = useT();
  const qc = useQueryClient();
  const s = useSettings();
  const newLook = useNewLook();
  const current: LookId = newLook ? "dusk" : "classic";
  const refs = useRef<Partial<Record<LookId, HTMLButtonElement | null>>>({});
  const deck = variant === "deck";
  const pick = (look: LookId) => {
    if (!s.data) return;
    if (look === current && typeof s.data.newLook === "boolean") return;
    void setNewLook(qc, look === "dusk");
  };
  const onKey = (e: KeyboardEvent<HTMLButtonElement>, look: LookId) => {
    // the Deck moves focus by itself (deck/focus.ts); the desktop radio group moves and picks with the arrows
    if (deck) return;
    const i = LOOKS.indexOf(look);
    const to = e.key === "Home" ? 0 : e.key === "End" ? LOOKS.length - 1
      : e.key === "ArrowRight" || e.key === "ArrowDown" ? (i + 1) % LOOKS.length
      : e.key === "ArrowLeft" || e.key === "ArrowUp" ? (i - 1 + LOOKS.length) % LOOKS.length : -1;
    if (to < 0) return;
    e.preventDefault();
    const next = LOOKS[to];
    refs.current[next]?.focus();
    pick(next);
  };
  const name = (look: LookId) => look === "dusk" ? t("newLook.look.dusk") : t("newLook.look.classic");
  const sub = (look: LookId) => look === "dusk" ? t("newLook.look.duskSub") : t("newLook.look.classicSub");
  return (
    <div id={id} role="radiogroup" aria-label={t("newLook.look.label")} className={"k-look-picker" + (deck ? " k-look-picker-deck" : "")} data-testid="look-picker">
      {LOOKS.map((look) => {
        const on = look === current;
        return (
          <button key={look} type="button" role="radio" aria-checked={on} disabled={!s.data}
            ref={(el) => { refs.current[look] = el; }}
            className={"k-look-card" + (on ? " on" : "")} data-look-card={look}
            tabIndex={deck || on ? 0 : -1}
            data-deck-id={deck ? `set-look-${look}` : undefined} data-deck-a={deck ? t("newLook.look.use") : undefined}
            onClick={() => pick(look)} onKeyDown={(e) => onKey(e, look)}>
            <span className="k-look-thumb">{look === "dusk" ? <DuskArt /> : <ClassicArt />}</span>
            <span className="k-look-text">
              <span className="k-look-name">{name(look)}</span>
              <span className="k-look-sub">{sub(look)}</span>
            </span>
            <span className="k-look-check" aria-hidden="true">
              <svg viewBox="0 0 12 12" focusable="false"><path d="M2.5 6.2l2.3 2.3 4.7-5" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" /></svg>
            </span>
          </button>
        );
      })}
    </div>
  );
}
