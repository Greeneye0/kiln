// Enabled packs can supply a literal cap before the first game start. More complex edits use the last composed
// registry result (including mod code); missing/unreadable results keep the vanilla cap. Native reads are bounded.
import { useQuery } from '@tanstack/react-query';
import { useGame, usePoll } from '../../api/hooks';
import { readRegistryPackLevelCap, readRegistryReport } from '../../registry/api';

export const VANILLA_LEVEL_CAP = 50;

export function characterLevelCap(text) {
  try {
    const report = JSON.parse(text);
    if (report?.format === 1 && Array.isArray(report.fields)) {
      const field = report.fields.find((f) => f?.registry === 'balance' && f.id === 'game:balance' && f.field === 'levelCap' && f.raw !== true);
      if (Number.isSafeInteger(field?.result) && field.result >= 1) return field.result;
    }
  } catch { /* no usable cap */ }
  return VANILLA_LEVEL_CAP;
}

/** Shared by both character views (Equipment also serves the Deck); keep each install's report separate. */
export function useCharacterLevelCap() {
  const { game } = useGame();
  const query = useQuery({
    queryKey: ['editor-level-cap', game?.id], enabled: !!game, retry: false,
    queryFn: () => readRegistryReport(game.id), select: characterLevelCap,
    refetchInterval: usePoll(10_000),
  });
  const pack = useQuery({
    queryKey: ['editor-pack-level-cap', game?.id], enabled: !!game, retry: false,
    queryFn: () => readRegistryPackLevelCap(game.id),
    select: (cap) => Number.isSafeInteger(cap) && cap >= 1 && cap <= 1000 ? cap : null,
    refetchInterval: usePoll(10_000),
  });
  return pack.data ?? query.data ?? VANILLA_LEVEL_CAP;
}
