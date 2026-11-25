import { Injectable, computed, inject, signal } from '@angular/core';
import {
  ApiError,
  DataBenderApi,
  type ExportKind,
  type FileInfo,
  type History,
  type Limits,
  type Operator,
  type Range,
  type ViewData,
} from './api';
import { SLIDER_MAX, sliderToHz } from './frequency-scale';
import { formatBytes, formatSeconds } from './format';
import { canReset, passesInForce } from './history';
import { Player, type Track } from './player';
import { ViewWindow } from './view-window';

/**
 * Silence minimal, en millisecondes, au bout duquel un geste de zoom ou de
 * défilement est jugé fini : une vue encore en route pour une fenêtre
 * dépassée est alors abandonnée. Il s'allonge avec le rythme du geste
 * ({@link VIEW_SETTLE_RHYTHM} fois l'écart le plus long entre ses derniers
 * crans), jusqu'à {@link VIEW_SETTLE_MAX_MS}.
 */
export const VIEW_SETTLE_MS = 100;
export const VIEW_SETTLE_MAX_MS = 500;
export const VIEW_SETTLE_RHYTHM = 2.5;
/** Crans dont l'écart donne le rythme du geste. */
const VIEW_RHYTHM_STEPS = 4;

/**
 * L'état de l'écran et ce qui le fait bouger : le fichier chargé, la fenêtre
 * visible, la zone et la bande visées, les réglages de destruction, le journal
 * et la barre d'état. Le serveur garde les octets ; ici, on décide de ce qu'on
 * lui demande.
 */
@Injectable({ providedIn: 'root' })
export class Workspace {
  private readonly api = inject(DataBenderApi);
  private readonly player = inject(Player);

  // ---------- fichier ----------
  readonly limits = signal<Limits>({ defaultMaxMb: 200, maxMbCeiling: 2000 });
  /** Taille maximale du prochain chargement, en Mo. */
  readonly maxMb = signal(200);
  readonly file = signal<FileInfo | null>(null);
  readonly history = signal<History | null>(null);
  readonly error = signal<string | null>(null);
  readonly status = signal('Prêt.');
  readonly loading = signal(false);
  readonly busy = signal(false);
  /** L'application native exporte par « Enregistrer sous » ; le web, par téléchargement. */
  readonly saveDialog = signal(false);
  readonly exporting = signal(false);

  // ---------- vue ----------
  /** Fenêtre demandée : le zoom et le défilement la font bouger aussitôt. */
  readonly target = signal(ViewWindow.full);
  /** Fenêtre des rendus affichés : poignées et têtes de lecture s'y calent. */
  readonly shown = signal(ViewWindow.full);
  readonly data = signal<ViewData | null>(null);

  // ---------- ciblage ----------
  /** Zone ciblée, en fractions du signal ; ses bornes se croisent pendant un glissé. */
  readonly region = signal<Range>({ start: 0, end: 1 });
  readonly regionLo = computed(() => Math.min(this.region().start, this.region().end));
  readonly regionHi = computed(() => Math.max(this.region().start, this.region().end));
  /** Bande visée, en positions de curseur sur l'échelle logarithmique (0 à 1000). */
  readonly bandLow = signal(0);
  readonly bandHigh = signal(SLIDER_MAX);
  readonly showBandBars = signal(true);
  readonly protectHeader = signal(true);

  // ---------- destruction ----------
  readonly operator = signal<Operator>('Xor');
  readonly densityPct = signal(15);
  readonly blockSize = signal(64);
  readonly xorMask = signal(0xff);
  readonly fixedValue = signal(0xff);
  readonly bitRotate = signal(1);
  readonly maxShiftBlocks = signal(8);
  readonly seedFixed = signal(false);
  readonly seedValue = signal(1234);

  // ---------- écoute ----------
  /** Pré-roll en dixièmes de seconde. */
  readonly preRollTenths = signal(20);
  readonly loopEnabled = signal(false);
  /** Boucle proposée par la dernière passe, active ou non. */
  readonly loopWindow = signal<Range | null>(null);

  readonly nyquist = computed(() => this.file()?.nyquist ?? 22050);
  readonly bandIsFull = computed(() => this.bandLow() === 0 && this.bandHigh() === SLIDER_MAX);
  readonly totalSeconds = computed(() => this.file()?.durationSeconds ?? 0);
  /** Revenir à l'original efface des passes : annulables, ou fusionnées et toujours appliquées. */
  readonly canReset = computed(() => canReset(this.history()));
  /** Les passes en vigueur, fusionnées comprises. */
  readonly passCount = computed(() => passesInForce(this.history()));

  private viewInFlight = false;
  private viewPending = false;
  private viewAbort: AbortController | null = null;
  private viewSettle: ReturnType<typeof setTimeout> | undefined;
  /** La vue en route remplace une vue abandonnée : elle arrive quoi qu'il en soit. */
  private viewProtected = false;
  private viewLastAsked = 0;
  private readonly viewGaps: number[] = [];

  constructor() {
    this.player.provider = (track) => this.trackUrl(track);
    this.player.onUnreadable = () =>
      this.status.set(
        "Lecture impossible : le header audio a été détruit, le fichier n'est plus décodable.",
      );
  }

  async init(): Promise<void> {
    // sans réponse, on reste sur le téléchargement, qui marche partout où il y a un navigateur
    void this.api.host().then(
      (host) => this.saveDialog.set(host.saveDialog),
      () => undefined,
    );
    try {
      const limits = await this.api.limits();
      this.limits.set(limits);
      this.maxMb.set(limits.defaultMaxMb);
    } catch (e) {
      this.status.set(message(e));
    }
  }

  // ---------- chargement ----------

  async load(file: File): Promise<void> {
    this.error.set(null);
    this.loading.set(true);
    this.status.set(`Chargement de ${file.name}…`);
    const previous = this.file();
    try {
      const info = await this.api.upload(file, this.maxMb());
      if (previous) void this.api.remove(previous.id);
      this.player.reset();
      this.player.duration = info.durationSeconds;
      this.file.set(info);
      this.history.set(info.history);
      this.region.set({ start: 0, end: 1 });
      this.loopWindow.set(null);
      this.target.set(ViewWindow.full);
      this.shown.set(ViewWindow.full);
      this.data.set(null);
      this.status.set('Fichier chargé.');
      await this.refreshView();
      if (this.file()?.id === info.id) this.player.setTrack('orig', this.api.audioUrl(info.id, 'original'));
    } catch (e) {
      this.error.set(message(e));
      this.status.set('Chargement impossible.');
    } finally {
      this.loading.set(false);
    }
  }

  // ---------- vue ----------

  /** Molette : zoome autour du point sous le pointeur. */
  zoomAt(anchor: number, factor: number): void {
    this.setView(this.target().zoomAt(anchor, factor, this.minSpan()));
  }

  panBy(delta: number): void {
    this.setView(this.target().panBy(delta));
  }

  /** Mini-carte : recentre la fenêtre sans changer son échelle. */
  recentre(fraction: number): void {
    this.setView(this.target().centeredOn(fraction));
  }

  zoomIn(): void {
    const t = this.target();
    this.zoomAt(t.start + t.span / 2, 2);
  }

  zoomOut(): void {
    const t = this.target();
    this.zoomAt(t.start + t.span / 2, 0.5);
  }

  zoomAll(): void {
    this.setView(ViewWindow.full);
  }

  /** Cadre la vue sur la zone ciblée, avec une marge pour voir ses bords. */
  zoomRegion(): void {
    const lo = this.regionLo();
    const hi = this.regionHi();
    const margin = Math.max((hi - lo) * 0.08, this.minSpan());
    this.setView(new ViewWindow(lo - margin, hi + margin));
  }

  /**
   * Ne redemande les rendus que si la fenêtre a vraiment bougé : défiler en
   * vue entière ne change rien, et relancerait un calcul complet par événement.
   */
  setView(next: ViewWindow): void {
    if (next.equals(this.target())) return;
    this.target.set(next);
    void this.refreshView();
  }

  /**
   * Un seul calcul en vol : les crans de molette arrivés entre-temps sont
   * fusionnés dans la fenêtre demandée, sinon la file s'allongerait plus vite
   * qu'elle ne se vide et le zoom continuerait après l'arrêt du geste.
   *
   * Pendant le geste, la vue en route arrive et s'affiche au passage. Dès
   * qu'il s'arrête, une vue encore en route pour une fenêtre dépassée est
   * abandonnée, et le serveur cesse de la calculer : la dernière fenêtre
   * part tout de suite au lieu d'attendre la fin d'un calcul devenu inutile.
   *
   * Un geste lent (un cran toutes les 100 à 250 ms) n'est pas fini entre deux
   * crans : le silence qui le termine se cale sur son rythme. Et une vue
   * lancée à la place d'une vue abandonnée n'est jamais abandonnée à son
   * tour : un geste, quel qu'il soit, voit toujours ses vues arriver.
   */
  async refreshView(): Promise<void> {
    const now = Date.now();
    if (this.viewLastAsked) {
      this.viewGaps.push(now - this.viewLastAsked);
      if (this.viewGaps.length > VIEW_RHYTHM_STEPS) this.viewGaps.shift();
    }
    this.viewLastAsked = now;
    this.viewPending = true;
    if (this.viewInFlight) {
      clearTimeout(this.viewSettle);
      const settle = Math.min(
        VIEW_SETTLE_MAX_MS,
        Math.max(VIEW_SETTLE_MS, VIEW_SETTLE_RHYTHM * Math.max(0, ...this.viewGaps)),
      );
      this.viewSettle = setTimeout(() => {
        if (this.viewPending && !this.viewProtected) this.viewAbort?.abort();
      }, settle);
      return;
    }
    this.viewInFlight = true;
    let afterAbort = false;
    try {
      while (this.viewPending) {
        this.viewPending = false;
        const file = this.file();
        if (!file) break;
        const target = this.target();
        const abort = new AbortController();
        this.viewAbort = abort;
        this.viewProtected = afterAbort;
        afterAbort = false;
        let data: ViewData;
        try {
          data = await this.api.view(file.id, target.start, target.end, abort.signal);
        } catch (e) {
          // abandonnée pour une fenêtre plus récente : celle-ci part aussitôt
          if (abort.signal.aborted) {
            afterAbort = true;
            continue;
          }
          throw e;
        }
        if (this.file()?.id !== file.id) break;
        this.data.set(data);
        this.shown.set(new ViewWindow(data.start, data.end));
      }
    } catch (e) {
      this.status.set(message(e));
    } finally {
      this.viewInFlight = false;
      this.viewAbort = null;
      clearTimeout(this.viewSettle);
    }
  }

  // ---------- destruction ----------

  async applyPass(): Promise<void> {
    const file = this.file();
    if (!file || this.busy()) return;
    this.busy.set(true);
    try {
      const nyquist = this.nyquist();
      const low = Math.min(this.bandLow(), this.bandHigh());
      const high = Math.max(this.bandLow(), this.bandHigh());
      const result = await this.api.pass(file.id, {
        operator: this.operator(),
        density: this.densityPct() / 100,
        blockSize: this.blockSize(),
        xorMask: this.xorMask(),
        fixedValue: this.fixedValue(),
        bitRotate: this.bitRotate(),
        maxShiftBlocks: this.maxShiftBlocks(),
        seed: this.seedFixed() ? this.seedValue() : null,
        protectHeader: this.protectHeader(),
        regionStart: this.regionLo(),
        regionEnd: this.regionHi(),
        bandLowHz: sliderToHz(low, nyquist),
        bandHighHz: sliderToHz(high, nyquist),
        preRollSeconds: this.preRollTenths() / 10,
      });
      // un autre fichier a été chargé pendant la passe : ce résultat n'est pas le sien
      if (this.file()?.id !== file.id) return;
      this.history.set(result.history);
      if (!result.applied) {
        this.status.set('Aucun bloc touché : augmente la densité ou élargis la zone.');
        return;
      }

      let status = `${result.label} → ${result.editCount} plage(s), ${formatBytes(result.bytesChanged)}.`;
      this.player.invalidate('dest');
      this.loopWindow.set(result.loop);
      // se replacer juste avant le premier octet détruit, pour entendre la transition
      const total = this.totalSeconds();
      if (this.loopEnabled() && result.loop) {
        this.player.setLoop(result.loop);
        status += ` Boucle ${formatSeconds(result.loop.start * total)} à ${formatSeconds(result.loop.end * total)}.`;
      } else {
        this.player.seek(result.seek);
        status += ` Lecture à ${formatSeconds(result.seekSeconds)}.`;
      }
      this.status.set(status);
      await this.refreshView();
      if (this.file()?.id !== file.id) return;

      // posée tout de suite, la piste détruite se bascule au clic droit sans attendre :
      // le lecteur n'en lit que l'en-tête, quelle que soit la taille du fichier
      this.preload('dest');
    } catch (e) {
      if (this.file()?.id === file.id) this.status.set(message(e));
    } finally {
      this.busy.set(false);
    }
  }

  undo(): Promise<void> {
    return this.step('undo', 'Annulé.');
  }

  redo(): Promise<void> {
    return this.step('redo', 'Rétabli.');
  }

  resetAll(): Promise<void> {
    return this.step('reset', "Retour à l'original.");
  }

  /** Active ou coupe la boucle sur la zone détruite par la dernière passe. */
  setLooping(enabled: boolean): void {
    this.loopEnabled.set(enabled);
    this.player.setLoop(enabled ? this.loopWindow() : null);
  }

  /**
   * Exporte l'état courant. Dans l'application native, un « Enregistrer
   * sous » : le serveur écrit le fichier là où l'utilisateur l'a choisi. Dans
   * un navigateur, le téléchargement de l'adresse d'export, sans Blob : une
   * erreur, rare (fichier oublié par le serveur), s'y montre comme un
   * téléchargement échoué plutôt que dans la barre d'état.
   */
  async exportFile(kind: ExportKind = 'repaired'): Promise<void> {
    const file = this.file();
    if (!file || this.exporting()) return;
    if (!this.saveDialog()) {
      download(this.api.exportUrl(file.id, kind));
      this.status.set('Export : le navigateur télécharge le fichier.');
      return;
    }
    this.exporting.set(true);
    try {
      const saved = await this.api.saveAs(file.id, kind);
      this.status.set(saved.saved ? `Exporté : ${saved.path}` : 'Export annulé.');
    } catch (e) {
      this.status.set(message(e));
    } finally {
      this.exporting.set(false);
    }
  }

  // ---------- interne ----------

  private async step(step: 'undo' | 'redo' | 'reset', done: string): Promise<void> {
    const file = this.file();
    if (!file || this.busy()) return;
    this.busy.set(true);
    try {
      const result = await this.api.step(file.id, step);
      // un autre fichier a été chargé entre-temps : ce résultat n'est pas le sien
      if (this.file()?.id !== file.id) return;
      this.history.set(result.history);
      if (!result.changed) return;
      this.status.set(done);
      this.player.invalidate('dest');
      await this.refreshView();
    } catch (e) {
      if (this.file()?.id === file.id) this.status.set(message(e));
    } finally {
      this.busy.set(false);
    }
  }

  private preload(track: Track): void {
    const url = this.trackUrl(track);
    if (url && !this.player.has(track)) this.player.setTrack(track, url);
  }

  /** L'adresse d'une piste pour l'état courant : le détruit porte la version du journal. */
  private trackUrl(track: Track): string | null {
    const file = this.file();
    if (!file) return null;
    return track === 'orig'
      ? this.api.audioUrl(file.id, 'original')
      : this.api.audioUrl(file.id, 'current', this.history()?.version);
  }

  private minSpan(): number {
    return this.file()?.minViewSpan ?? 1e-4;
  }
}

/** Fait télécharger une adresse au navigateur, sous le nom que donne le serveur. */
function download(url: string): void {
  const link = document.createElement('a');
  link.href = url;
  link.download = '';
  document.body.appendChild(link);
  link.click();
  link.remove();
}

function message(e: unknown): string {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : String(e);
}
