import { useId } from "react";
import type { Heat } from "../shell/Stage";

// Keep the sparks in the same place as the launch state changes. The small
// brighter flecks are concentrated at the mouth, leaving the crown dark.
const embers = (() => {
  let seed = 840;
  const rand = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
  return Array.from({ length: 98 }, () => {
    const y = 105 + Math.sqrt(rand()) * 245;
    const x = 240 + (rand() - .5) * Math.min(315, y * 1.75);
    const radius = .35 + rand() ** 4 * 1.25;
    return { x, y, radius, opacity: .18 + rand() * .78 };
  });
})();

export interface KilnArchProps {
  heat?: Heat;
  className?: string;
}

/** The same hearth on desktop and Deck. Its lip meets the launch control.
 * The metal, engraved dial and stone texture are static even during launch. */
export function KilnArch({ heat = "idle", className }: KilnArchProps) {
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
        <filter id={id + "-grain"}>
          <feTurbulence type="fractalNoise" baseFrequency=".62" numOctaves="2" stitchTiles="stitch" />
        </filter>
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
            {embers.map(({ x, y, radius, opacity }, i) => (
              <g key={i} opacity={opacity} transform={`translate(${x.toFixed(1)} ${y.toFixed(1)}) rotate(22)`}>
                {radius > 1 && <circle r={radius * 7} fill={paint("coal")} />}
                <ellipse rx={radius * .75} ry={radius * 1.5} fill={radius > 1.15 ? "#ffcf76" : "#ff8e32"} />
              </g>
            ))}
          </g>
        </g>
      )}
      <rect className="k-d6-arch-grain" width="480" height="350" filter={paint("grain")} opacity=".064" />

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
}
