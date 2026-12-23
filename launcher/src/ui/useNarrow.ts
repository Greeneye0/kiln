import { useEffect, useState } from "react";

/** True in a window at most `px` wide (640: a phone's): a table keeps the columns that fit. */
export function useNarrow(px = 640) {
  const [narrow, setNarrow] = useState(() => typeof matchMedia === "function" && matchMedia(`(max-width: ${px}px)`).matches);
  useEffect(() => {
    if (typeof matchMedia !== "function") return;
    const m = matchMedia(`(max-width: ${px}px)`);
    const on = () => setNarrow(m.matches);
    m.addEventListener("change", on);
    return () => m.removeEventListener("change", on);
  }, [px]);
  return narrow;
}
