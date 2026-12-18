// What Kiln Doctor last found for a game (its page's scan, `doctor_scan`), read from the cache only: Hearth Dusk's
// Tools button and its Doctor item carry a dot, and Play's Mod Health opens Doctor, while that scan has a problem or a
// warning (33.12). Nothing here runs a scan: the Doctor page and its quick check before Play do.
import { useQuery } from "@tanstack/react-query";
import * as api from "../api/commands";

/** The Doctor page's own query key (pages/DoctorPage.tsx doctorKey), written out to keep the page out of the shell. */
const doctorScanKey = (gameId: string) => ["doctor_scan", gameId] as const;

/** How many problems and warnings the last Doctor scan of `gameId` found (0: none, or no scan yet). */
export function useDoctorAttention(gameId: string | null | undefined): number {
  const scan = useQuery({
    queryKey: doctorScanKey(gameId ?? ""),
    queryFn: () => api.doctorScan(gameId!),
    enabled: false,
    staleTime: Infinity,
  });
  return (scan.data?.findings ?? []).filter((f) => f.level === "problem" || f.level === "warning").length;
}
