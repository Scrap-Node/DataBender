/**
 * Échelle logarithmique des fréquences, comme `DataBender.Core.FrequencyScale` :
 * chaque octave occupe la même largeur, ce qui correspond à l'oreille. Sert au
 * curseur de bande et aux repères posés sur le spectrogramme, qui restent ainsi
 * alignés.
 */
export const MIN_HZ = 20;
export const SLIDER_MAX = 1000;

const KHZ = new Intl.NumberFormat('fr-FR', { maximumFractionDigits: 1 });

/** Position de curseur (0 à 1000) → Hz. */
export function sliderToHz(slider: number, nyquist: number): number {
  const t = Math.min(1, Math.max(0, slider / SLIDER_MAX));
  return MIN_HZ * Math.pow(nyquist / MIN_HZ, t);
}

/** Hz → position verticale [0, 1] sur l'axe du spectrogramme. */
export function hzToPosition(hz: number, nyquist: number): number {
  if (nyquist <= MIN_HZ) return 0;
  const clamped = Math.min(nyquist, Math.max(MIN_HZ, hz));
  return Math.log(clamped / MIN_HZ) / Math.log(nyquist / MIN_HZ);
}

/** « 440 Hz », « 2,5 kHz ». */
export function formatHz(hz: number): string {
  return hz >= 1000 ? `${KHZ.format(hz / 1000)}\u00a0kHz` : `${Math.round(hz)}\u00a0Hz`;
}
