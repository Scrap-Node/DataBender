import type { Wave } from '../core/api';

export type Rgb = [number, number, number];

/**
 * Prépare un canvas à la taille de son élément, en pixels physiques : sans ça,
 * le tracé serait flou sur un écran Retina.
 */
export function prepare(
  canvas: HTMLCanvasElement,
): { ctx: CanvasRenderingContext2D; w: number; h: number } | null {
  const ctx = canvas.getContext('2d');
  if (!ctx) return null;
  const dpr = window.devicePixelRatio || 1;
  const rect = canvas.getBoundingClientRect();
  const w = Math.max(1, Math.floor(rect.width));
  const h = Math.max(1, Math.floor(rect.height));
  canvas.width = w * dpr;
  canvas.height = h * dpr;
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);
  return { ctx, w, h };
}

/** Enveloppe d'une forme d'onde : le max au-dessus de l'axe, le min en dessous. */
export function drawWave(canvas: HTMLCanvasElement, wave: Wave, fill: string, axis?: string): void {
  const p = prepare(canvas);
  if (!p) return;
  const { ctx, w, h } = p;
  const mid = h / 2;
  if (axis) {
    ctx.strokeStyle = axis;
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(0, mid);
    ctx.lineTo(w, mid);
    ctx.stroke();
  }
  const n = wave.min.length;
  ctx.fillStyle = fill;
  ctx.beginPath();
  ctx.moveTo(0, mid);
  for (let i = 0; i < n; i++) ctx.lineTo((i / n) * w, mid - wave.max[i] * mid);
  for (let i = n - 1; i >= 0; i--) ctx.lineTo((i / n) * w, mid - wave.min[i] * mid);
  ctx.closePath();
  ctx.fill();
}

/**
 * Diff d'octets : une barre par colonne, d'autant plus haute et franche que la
 * colonne a été touchée. Les deux bornes de la rampe sont des jetons : son sens
 * s'inverse avec le thème.
 */
export function drawDiff(canvas: HTMLCanvasElement, diff: number[], lo: Rgb, hi: Rgb): void {
  const p = prepare(canvas);
  if (!p) return;
  const { ctx, w, h } = p;
  const n = diff.length;
  const bw = Math.max(1, w / n + 0.6);
  for (let i = 0; i < n; i++) {
    const d = Math.min(1, Math.max(0, diff[i]));
    if (d <= 0) continue;
    const bh = Math.max(2, d * h);
    const mix = (k: number) => Math.round(lo[k] + (hi[k] - lo[k]) * d);
    ctx.fillStyle = `rgba(${mix(0)}, ${mix(1)}, ${mix(2)}, ${0.42 + 0.58 * d})`;
    ctx.fillRect((i / n) * w, h - bh, bw, bh);
  }
}

/**
 * Spectrogramme : dessiné dans une image à la taille des données, que le canvas
 * étire ensuite ; bien plus rapide que des milliers de rectangles. La rampe
 * plancher → milieu → crête tient dans une table de 256 entrées, une par
 * intensité possible.
 */
export function drawSpectro(
  canvas: HTMLCanvasElement,
  cells: Uint8Array,
  cols: number,
  rows: number,
  ramp: [Rgb, Rgb, Rgb],
): void {
  const p = prepare(canvas);
  if (!p || !cols || !rows || cells.length < cols * rows) return;
  const { ctx, w, h } = p;
  const [s0, s1, s2] = ramp;
  const lut = new Uint8Array(256 * 3);
  for (let i = 0; i < 256; i++) {
    // Exposants de la rampe d'origine : sans eux, le bruit de fond remonte et
    // le spectrogramme devient un aplat sans structure lisible.
    const t = Math.pow(i / 255, 1.6);
    const low = t < 0.5;
    const u = low ? Math.pow(t * 2, 1.4) : (t - 0.5) * 2;
    const a = low ? s0 : s1;
    const b = low ? s1 : s2;
    for (let k = 0; k < 3; k++) lut[i * 3 + k] = a[k] + (b[k] - a[k]) * u;
  }

  const img = new ImageData(cols, rows);
  for (let c = 0; c < cols; c++) {
    for (let r = 0; r < rows; r++) {
      const v = cells[c * rows + r];
      // ligne 0 = grave, dessinée en bas
      const px = ((rows - 1 - r) * cols + c) * 4;
      img.data[px] = lut[v * 3];
      img.data[px + 1] = lut[v * 3 + 1];
      img.data[px + 2] = lut[v * 3 + 2];
      img.data[px + 3] = 255;
    }
  }
  const off = document.createElement('canvas');
  off.width = cols;
  off.height = rows;
  off.getContext('2d')?.putImageData(img, 0, 0);
  ctx.imageSmoothingEnabled = true;
  ctx.drawImage(off, 0, 0, w, h);
}

/** Le spectrogramme arrive en base64 dans le JSON. */
export function decodeBase64(value: string): Uint8Array {
  const bin = atob(value);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}
