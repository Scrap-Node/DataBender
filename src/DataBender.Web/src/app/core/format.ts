const ONE_DECIMAL = new Intl.NumberFormat('fr-FR', {
  minimumFractionDigits: 1,
  maximumFractionDigits: 1,
});
const TWO_DECIMALS = new Intl.NumberFormat('fr-FR', {
  minimumFractionDigits: 2,
  maximumFractionDigits: 2,
});
const THREE_DECIMALS = new Intl.NumberFormat('fr-FR', {
  minimumFractionDigits: 3,
  maximumFractionDigits: 3,
});

/** Espace insécable entre un nombre et son unité, comme le veut l'usage. */
const nb = (value: string, unit: string) => `${value}\u00a0${unit}`;

/** « 512 o », « 1,5 Ko », « 3,2 Mo ». */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return nb(String(bytes), 'o');
  if (bytes < 1024 * 1024) return nb(ONE_DECIMAL.format(bytes / 1024), 'Ko');
  return nb(ONE_DECIMAL.format(bytes / (1024 * 1024)), 'Mo');
}

/** Une durée en secondes, avec un chiffre après la virgule. */
export function formatSeconds(seconds: number): string {
  return nb(ONE_DECIMAL.format(seconds), 's');
}

/** Un instant du signal, en s ou en ms selon l'échelle visible. */
export function formatStamp(fraction: number, totalSeconds: number, viewSpan: number): string {
  const s = fraction * totalSeconds;
  const visible = viewSpan * totalSeconds;
  if (visible < 1) return nb(String(Math.round(s * 1000)), 'ms');
  return visible < 20 ? nb(THREE_DECIMALS.format(s), 's') : formatSeconds(s);
}

/** La durée visible : « 850 ms », « 4,20 s ». */
export function formatSpan(viewSpan: number, totalSeconds: number): string {
  const s = viewSpan * totalSeconds;
  return s < 1 ? nb(String(Math.round(s * 1000)), 'ms') : nb(TWO_DECIMALS.format(s), 's');
}

/** Un pourcentage à deux décimales. */
export function formatPercent(value: number): string {
  return nb(TWO_DECIMALS.format(value), '%');
}

/** Un octet en hexadécimal : « 0xFF ». */
export function formatHex(value: number): string {
  return `0x${Math.round(value).toString(16).toUpperCase().padStart(2, '0')}`;
}
