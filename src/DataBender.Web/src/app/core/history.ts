import type { History } from './api';

/**
 * Le retour à l'original change-t-il quelque chose : des passes annulables,
 * ou des passes fusionnées, qui restent appliquées une fois tout annulé. La
 * même règle que le serveur.
 */
export function canReset(history: History | null): boolean {
  return !!history && (history.canUndo || history.mergedPasses > 0);
}

/** Les passes en vigueur : les annulables et celles qui ont fusionné. */
export function passesInForce(history: History | null): number {
  return history ? history.passes + history.mergedPasses : 0;
}
