import { Fragment, memo, useId } from "react";
import type { Heat } from "../shell/Stage";

// Keep the sparks in the same place as the launch state changes. The small
// brighter flecks are concentrated at the mouth, leaving the crown dark.
// Each spark's numbers are worked out once here; its opacity sits on its own fills (fill-opacity), not on a group:
// a group's opacity makes the renderer paint it into a layer of its own first, 98 of them per repaint, which software
// renderers (WebKitGTK without the GPU, CPU-only test runners) pay for in full.
export const KILN_ARCH_EMBERS = (() => {
  let seed = 840;
  const rand = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
  return Array.from({ length: 98 }, () => {
    const y = 105 + Math.sqrt(rand()) * 245;
    const x = 240 + (rand() - .5) * Math.min(315, y * 1.75);
    const radius = .35 + rand() ** 4 * 1.25;
    const opacity = .18 + rand() * .78;
    return {
      cx: x.toFixed(1), cy: y.toFixed(1), at: `translate(${x.toFixed(1)} ${y.toFixed(1)}) rotate(22)`,
      glow: radius > 1 ? (radius * 7).toFixed(2) : null, rx: (radius * .75).toFixed(2), ry: (radius * 1.5).toFixed(2),
      hot: radius > 1.15, opacity: Number(opacity.toFixed(3)),
    };
  });
})();

/** The stone's grain: a 64×64 noise tile baked once (1.8 KB PNG). It replaces a live `feTurbulence` filter, which the
 *  renderer re-ran over the whole arch on every repaint (any glow, ember or heat change): the costliest thing the
 *  launcher drew without the GPU (33.12 brief B2). */
export const KILN_ARCH_GRAIN = "data:image/png;base64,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";

export interface KilnArchProps {
  heat?: Heat;
  className?: string;
}

/** The same hearth on desktop and Deck. Its lip meets the launch control.
 * The metal, engraved dial and stone texture are static even during launch. Memoized: the Play page renders often (its
 * status, timers, the list), the hearth only changes with its heat. */
export const KilnArch = memo(function KilnArch({ heat = "idle", className }: KilnArchProps) {
  const id = useId().replace(/[^a-zA-Z0-9_-]/g, "");
  const paint = (name: string) => `url(#${id}-${name})`;
  const lit = heat !== "unlit";
  const arch = (r: number) => `M${240 - r} 360V229a${r} ${r} 0 0 1 ${r * 2} 0V360`;

  return (
    <svg className={`k-d6-arch heat-${heat}${className ? " " + className : ""}`}
      viewBox="0 0 480 350" preserveAspectRatio="xMidYMax meet" aria-hidden="true" focusable="false">
      <defs>
        <linearGradient id={id + "-steel"} x2="0" y2="1">
          <stop stopColor="#3a3029" />
          <stop offset=".28" stopColor="#211d1a" />
          <stop offset=".7" stopColor="#120f0e" />
          <stop offset="1" stopColor="#3b2116" />
        </linearGradient>
        <linearGradient id={id + "-bevel"} x2="0" y2="1">
          <stop stopColor="#97735a" />
          <stop offset=".26" stopColor="#49372e" />
          <stop offset=".58" stopColor="#54311f" />
          <stop offset="1" stopColor={lit ? "#ff9a44" : "#483e36"} />
        </linearGradient>
        <linearGradient id={id + "-brass"} x2="0" y2="1">
          <stop stopColor="#ffd893" />
          <stop offset=".5" stopColor="#f49443" />
          <stop offset="1" stopColor="#ab4a22" />
        </linearGradient>
        <radialGradient id={id + "-light"} cx=".5" cy="1" r=".84">
          <stop stopColor="#ffb148" />
          <stop offset=".15" stopColor="#ff691b" stopOpacity=".8" />
          <stop offset=".38" stopColor="#cf430c" stopOpacity=".42" />
          <stop offset=".76" stopColor="#8c320e" stopOpacity=".14" />
          <stop offset="1" stopColor="#8c320e" stopOpacity="0" />
        </radialGradient>
        <radialGradient id={id + "-coal"}>
          <stop stopColor="#ff7820" stopOpacity=".35" />
          <stop offset="1" stopColor="#ff5c18" stopOpacity="0" />
        </radialGradient>
        <pattern id={id + "-grain"} width="32" height="32" patternUnits="userSpaceOnUse">
          <image href={KILN_ARCH_GRAIN} width="32" height="32" preserveAspectRatio="none" />
        </pattern>
      </defs>

      <g fill="none" stroke={paint("bevel")}>
        <path d={arch(226)} opacity=".19" />
        <path d={arch(215)} opacity=".25" />
        <path d={arch(202)} fill="#100d0b" strokeWidth="6" stroke="#100e0c" />
        <path d={arch(200)} fill={paint("steel")} />
        <path d={arch(192)} opacity=".42" />
        <path d={arch(188)} strokeDasharray="1 6.38" strokeWidth="4" opacity=".65" />
        <path d={arch(182)} stroke="#130e0b" strokeWidth="3" />
        <path d={arch(180)} fill="#100d0c" strokeWidth="1.5" />
        <path d={arch(169)} fill={paint("steel")} opacity=".6" />
        <path d={arch(162)} fill="#100d0c" strokeWidth="2" />
        <path d={arch(153)} opacity=".55" />
        {[-60, -30, 0, 30, 60].map((angle) => (
          <path key={angle} transform={`rotate(${angle} 240 229)`} d="M240 31l4 10-4 9-4-9Z" fill="#201812" />
        ))}
      </g>

      {lit && (
        <g className="k-d6-arch-glow">
          <path d={arch(162)} fill={paint("light")} />
          <ellipse cx="240" cy="356" rx="236" ry="85" fill={paint("coal")} />
          <g className="k-d6-arch-embers">
            {KILN_ARCH_EMBERS.map((e, i) => (
              <Fragment key={i}>
                {e.glow && <circle cx={e.cx} cy={e.cy} r={e.glow} fill={paint("coal")} fillOpacity={e.opacity} />}
                <ellipse transform={e.at} rx={e.rx} ry={e.ry} fill={e.hot ? "#ffcf76" : "#ff8e32"} fillOpacity={e.opacity} />
              </Fragment>
            ))}
          </g>
        </g>
      )}
      <rect className="k-d6-arch-grain" width="480" height="350" fill={paint("grain")} opacity=".05" />

      {/* Kiln's diamond, suspended inside its arch. */}
      <g transform="translate(240 181)" className="k-d6-arch-stone">
        {lit && <circle r="72" fill={paint("coal")} />}
        <g stroke={lit ? paint("brass") : "#685748"} fill="none">
          <path d="M0-77v31m0 92v13M-81 0h37m88 0h37" opacity=".4" />
          <path d="M-37 0 0-46 37 0 0 39Z" opacity=".48" />
          <path d="M-26 0 0-33 26 0 0 27Z" />
          <path d="M-45-3l3 3-3 3-3-3ZM45-3l3 3-3 3-3-3Z" />
        </g>
        <path d="M0-23 18 0 0 18-18 0Z" fill={lit ? paint("brass") : "#685748"} />
        <path d="M0-23V0h-18Z" fill="#ffedb6" opacity={lit ? .74 : .2} />
        <path d="M0 18V0h18Z" fill="#85340e" opacity=".55" />
      </g>
    </svg>
  );
});
