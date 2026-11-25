import type { History } from './api';
import { canReset, passesInForce } from './history';

const history = (over: Partial<History>): History => ({
  passes: 0,
  canUndo: false,
  canRedo: false,
  totalChanged: 0,
  changedPct: 0,
  version: 0,
  mergedPasses: 0,
  ...over,
});

describe('history', () => {
  it('permet de revenir à l’original tant qu’une passe fusionnée reste appliquée', () => {
    // 21 passes, puis tout ce qui s'annule annulé : la plus ancienne a fusionné
    const h = history({
      passes: 0,
      canUndo: false,
      canRedo: true,
      totalChanged: 4096,
      mergedPasses: 1,
    });
    expect(canReset(h)).toBe(true);
    expect(passesInForce(h)).toBe(1);
  });

  it('compte toutes les passes en vigueur, au-delà de 20', () => {
    expect(passesInForce(history({ passes: 20, canUndo: true, mergedPasses: 5 }))).toBe(25);
  });

  it('n’a rien à effacer sur l’original', () => {
    expect(canReset(history({ canRedo: true }))).toBe(false);
    expect(canReset(null)).toBe(false);
    expect(passesInForce(null)).toBe(0);
  });
});
