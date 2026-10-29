import {
  ChangeDetectionStrategy,
  Component,
  DOCUMENT,
  DestroyRef,
  ElementRef,
  afterRenderEffect,
  computed,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import {
  ScrapButton,
  ScrapDocTab,
  ScrapEmptyState,
  ScrapIcon,
  ScrapIconButton,
  ScrapRuler,
  ScrapSegment,
  ScrapSegmented,
  ScrapTheme,
  ScrapTooltip,
  ScrapTransport,
} from '@scrapnode/scrap-ui';
import type { ViewData } from '../core/api';
import { MIN_HZ, SLIDER_MAX, formatHz } from '../core/frequency-scale';
import { formatPercent, formatSpan } from '../core/format';
import { Player, type Track } from '../core/player';
import { Workspace } from '../core/workspace';
import { decodeBase64, drawDiff, drawSpectro, drawWave } from './draw';

const MAGNIFICATION = new Intl.NumberFormat('fr-FR', { maximumFractionDigits: 1 });
const clamp01 = (v: number) => Math.min(1, Math.max(0, v));

/**
 * La scène : l'onglet du fichier, puis un cadre unique — mini-carte, règle,
 * voies original et détruit, spectre du détruit avec la bande visée, diff
 * d'octets, traversés par la zone ciblée et la tête de lecture — et le
 * transport, qui porte l'écoute et le zoom. Tout est en fractions du signal ; l'affichage passe par la
 * fenêtre des rendus reçus (`shown`), pour que poignées et têtes de lecture
 * tombent sur les tracés.
 */
@Component({
  selector: 'db-stage',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ScrapButton,
    ScrapDocTab,
    ScrapEmptyState,
    ScrapIcon,
    ScrapIconButton,
    ScrapRuler,
    ScrapSegment,
    ScrapSegmented,
    ScrapTooltip,
    ScrapTransport,
  ],
  templateUrl: './stage.html',
  styleUrl: './stage.scss',
})
export class Stage {
  protected readonly ws = inject(Workspace);
  protected readonly player = inject(Player);
  private readonly theme = inject(ScrapTheme);
  private readonly document = inject(DOCUMENT);

  private readonly overviewCanvas = viewChild<ElementRef<HTMLCanvasElement>>('overviewCanvas');
  private readonly origCanvas = viewChild<ElementRef<HTMLCanvasElement>>('origCanvas');
  private readonly destCanvas = viewChild<ElementRef<HTMLCanvasElement>>('destCanvas');
  private readonly spectroCanvas = viewChild<ElementRef<HTMLCanvasElement>>('spectroCanvas');
  private readonly diffCanvas = viewChild<ElementRef<HTMLCanvasElement>>('diffCanvas');
  private readonly overlay = viewChild<ElementRef<HTMLElement>>('overlay');
  private readonly transport = viewChild(ScrapTransport);

  /** Avance à chaque redimensionnement : les canvas se redessinent à la nouvelle taille. */
  private readonly size = signal(0);
  private readonly cells = new WeakMap<ViewData, Uint8Array>();

  private dragging: 'start' | 'end' | null = null;
  private dragEndedAt = 0;
  private panning = false;

  // ---------- libellés ----------

  protected readonly spanLabel = computed(() =>
    formatSpan(this.ws.shown().span, this.ws.totalSeconds()),
  );
  protected readonly magnification = computed(() =>
    MAGNIFICATION.format(this.ws.shown().magnification),
  );
  protected readonly spectroAxis = computed(
    () => `${formatHz(MIN_HZ)} à ${formatHz(this.ws.nyquist())}, échelle log`,
  );
  /** La règle gradue la fenêtre des rendus affichés, en secondes. */
  protected readonly ruler = computed(() => {
    const v = this.ws.shown();
    const total = this.ws.totalSeconds();
    return { start: v.start * total, end: v.end * total };
  });
  protected readonly time = computed(() => this.player.position() * this.ws.totalSeconds());
  protected readonly changedPct = computed(() => formatPercent(this.ws.history()?.changedPct ?? 0));

  // ---------- repères, en % de la largeur affichée ----------

  protected readonly handles = computed(() => {
    const v = this.ws.shown();
    const lo = v.toView(this.ws.regionLo());
    const hi = v.toView(this.ws.regionHi());
    // une poignée hors de la fenêtre n'est pas saisissable : cachée plutôt
    // que collée au bord, où elle mentirait sur la position réelle
    const visible = (x: number) => x >= -0.001 && x <= 1.001;
    return {
      lo: lo * 100,
      hi: hi * 100,
      loVisible: visible(lo),
      hiVisible: visible(hi),
      shadeLeft: clamp01(lo) * 100,
      shadeRight: clamp01(hi) * 100,
    };
  });

  /** Têtes de lecture : zoomé, la lecture sort vite du cadre, et le trait avec. */
  protected readonly head = computed(() => {
    const v = this.ws.shown().toView(this.player.position());
    return { left: v * 100, visible: v >= 0 && v <= 1 };
  });

  protected readonly loopZone = computed(() => {
    const loop = this.player.loop();
    if (!loop) return null;
    const v = this.ws.shown();
    const a = clamp01(v.toView(loop.start));
    const b = clamp01(v.toView(loop.end));
    return b <= 0 || a >= 1 || b - a <= 0 ? null : { left: a * 100, width: (b - a) * 100 };
  });

  /** Bande visée sur l'axe du spectre : 0 en bas (grave), 1 en haut (aigu). */
  protected readonly band = computed(() => {
    const lo = Math.min(this.ws.bandLow(), this.ws.bandHigh()) / SLIDER_MAX;
    const hi = Math.max(this.ws.bandLow(), this.ws.bandHigh()) / SLIDER_MAX;
    return { lo: lo * 100, hi: hi * 100 };
  });

  protected readonly overview = computed(() => {
    const v = this.ws.shown();
    return {
      regionLeft: this.ws.regionLo() * 100,
      regionWidth: Math.max(0, this.ws.regionHi() - this.ws.regionLo()) * 100,
      windowLeft: v.start * 100,
      windowWidth: v.span * 100,
    };
  });

  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    let frame = 0;
    const observer = new ResizeObserver(() => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => this.size.update((n) => n + 1));
    });
    observer.observe(host);
    inject(DestroyRef).onDestroy(() => observer.disconnect());

    // Les canvas suivent les rendus, le thème et la taille
    afterRenderEffect(() => {
      const data = this.ws.data();
      this.theme.theme();
      this.size();
      const canvases = [
        this.origCanvas(),
        this.destCanvas(),
        this.spectroCanvas(),
        this.diffCanvas(),
      ];
      if (!data || canvases.some((c) => !c)) return;
      untracked(() => this.draw(data));
    });

    // La silhouette du fichier entier ne bouge qu'au chargement
    afterRenderEffect(() => {
      const file = this.ws.file();
      this.theme.theme();
      this.size();
      const canvas = this.overviewCanvas()?.nativeElement;
      if (!file || !canvas) return;
      untracked(() =>
        drawWave(canvas, file.overview, this.theme.rgba('--scrap-data-original', 0.85)),
      );
    });
  }

  // ---------- dessin ----------

  private draw(data: ViewData): void {
    const t = this.theme;
    const axis = t.color('--scrap-line');
    // trace neutre pour l'intact, cuivre pour l'abîmé : jamais l'inverse
    drawWave(
      this.origCanvas()!.nativeElement,
      data.original,
      t.rgba('--scrap-data-original', 0.92),
      axis,
    );
    drawWave(
      this.destCanvas()!.nativeElement,
      data.current,
      t.rgba('--scrap-data-altered', 0.92),
      axis,
    );
    drawDiff(
      this.diffCanvas()!.nativeElement,
      data.diff,
      t.rgb('--scrap-data-diff-lo'),
      t.rgb('--scrap-data-diff-hi'),
    );
    let cells = this.cells.get(data);
    if (!cells) {
      cells = decodeBase64(data.spectro.cells);
      this.cells.set(data, cells);
    }
    drawSpectro(
      this.spectroCanvas()!.nativeElement,
      cells,
      data.spectro.columns,
      data.spectro.rows,
      [
        t.rgb('--scrap-data-spectro-0'),
        t.rgb('--scrap-data-spectro-1'),
        t.rgb('--scrap-data-spectro-2'),
      ],
    );
  }

  // ---------- zone ciblée ----------

  protected onHandleDown(event: PointerEvent, handle: 'start' | 'end'): void {
    event.preventDefault();
    // La poignée de début est dessinée au minimum, celle de fin au maximum :
    // la zone doit être dans cet ordre AVANT de dire laquelle on tient, sinon
    // après un croisement on écrirait dans la borne opposée.
    this.ws.region.set({ start: this.ws.regionLo(), end: this.ws.regionHi() });
    this.dragging = handle;
    (event.target as HTMLElement).setPointerCapture(event.pointerId);
    this.document.body.classList.add('db-dragging');
  }

  protected onHandleMove(event: PointerEvent): void {
    const handle = this.dragging;
    const overlay = this.overlay()?.nativeElement;
    if (!handle || !overlay) return;
    const v = fractionIn(event, overlay);
    if (v === null) return;
    const f = clamp01(this.ws.shown().toFile(v));
    this.ws.region.update((r) => ({ ...r, [handle]: f }));
  }

  protected onHandleUp(): void {
    if (!this.dragging) return;
    this.dragging = null;
    this.ws.region.set({ start: this.ws.regionLo(), end: this.ws.regionHi() });
    this.dragEndedAt = performance.now();
    this.document.body.classList.remove('db-dragging');
  }

  /** Au clavier : flèches pour un centième de la vue, Maj pour un dixième. */
  protected onHandleKey(event: KeyboardEvent, handle: 'start' | 'end'): void {
    const step = this.ws.shown().span * (event.shiftKey ? 0.1 : 0.01);
    const delta = { ArrowLeft: -step, ArrowDown: -step, ArrowRight: step, ArrowUp: step }[
      event.key
    ];
    if (delta === undefined) return;
    event.preventDefault();
    const lo = this.ws.regionLo();
    const hi = this.ws.regionHi();
    this.ws.region.set(
      handle === 'start'
        ? { start: clamp01(Math.min(hi, lo + delta)), end: hi }
        : { start: lo, end: clamp01(Math.max(lo, hi + delta)) },
    );
  }

  // ---------- écrans ----------

  /** Un clic sur une voie pose la tête de lecture. */
  protected onScreenClick(event: MouseEvent): void {
    // le relâchement d'un glissé produit un clic juste après : ignoré
    if (performance.now() - this.dragEndedAt < 250) return;
    const v = fractionIn(event, event.currentTarget as HTMLElement);
    if (v !== null) this.player.seek(this.ws.shown().toFile(v));
  }

  /** Molette : zoom autour du pointeur ; Maj ou geste horizontal : défilement. */
  protected onWheel(event: WheelEvent): void {
    const screen = event.currentTarget as HTMLElement;
    const v = fractionIn(event, screen);
    if (v === null) return;
    event.preventDefault();
    if (event.shiftKey || Math.abs(event.deltaX) > Math.abs(event.deltaY)) {
      const amount = (event.shiftKey ? event.deltaY : event.deltaX) || event.deltaY;
      this.ws.panBy((amount / screen.clientWidth) * this.ws.target().span);
      return;
    }
    this.ws.zoomAt(this.ws.shown().toFile(v), Math.pow(1.0016, -event.deltaY));
  }

  /** Clic droit sur la scène : bascule entre l'original et le détruit. */
  protected onContextMenu(event: MouseEvent): void {
    event.preventDefault();
    void this.player.swap();
  }

  // ---------- mini-carte ----------

  protected onOverviewDown(event: PointerEvent): void {
    event.preventDefault();
    this.panning = true;
    (event.currentTarget as HTMLElement).setPointerCapture(event.pointerId);
    this.recentreFrom(event);
  }

  protected onOverviewMove(event: PointerEvent): void {
    if (this.panning) this.recentreFrom(event);
  }

  protected onOverviewUp(): void {
    this.panning = false;
  }

  private recentreFrom(event: PointerEvent): void {
    const f = fractionIn(event, event.currentTarget as HTMLElement);
    if (f !== null) this.ws.recentre(f);
  }

  // ---------- transport ----------

  protected async togglePlayback(): Promise<void> {
    await this.player.toggle(this.player.active());
    // The transport flips its own state on click. When the track is unreadable the player stays
    // stopped, the bound value never changes, and the transport would keep showing Pause.
    this.transport()?.playing.set(this.player.playing() !== null);
  }

  /** Choisir l'autre piste, c'est basculer au même endroit, comme au clic droit. */
  protected onTrackChange(track: Track): void {
    if (track !== this.player.active()) void this.player.swap();
  }

  protected onSeek(seconds: number): void {
    const total = this.ws.totalSeconds();
    this.player.seek(total > 0 ? seconds / total : 0);
  }
}

/**
 * Position horizontale du pointeur, en fraction [0, 1] de la zone dessinée
 * d'un élément : sa padding-box, où s'inscrivent canvas et repères, pas sa
 * border-box, qui compte en plus la bordure de l'écran.
 */
function fractionIn(event: MouseEvent, el: HTMLElement): number | null {
  const w = el.clientWidth;
  if (w <= 0) return null;
  const left = el.getBoundingClientRect().left + el.clientLeft;
  return clamp01((event.clientX - left) / w);
}
