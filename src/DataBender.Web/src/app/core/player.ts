import { Injectable, signal } from '@angular/core';
import type { Range } from './api';

/** L'original ou le détruit. */
export type Track = 'orig' | 'dest';

interface Loaded {
  url: string;
  el: HTMLAudioElement;
}

const clamp01 = (v: number) => Math.min(1, Math.max(0, v));

/**
 * Écoute : deux pistes, l'original et le détruit, qui partagent une tête de
 * lecture. Une seule joue à la fois, pour comparer et non superposer ; la
 * barre d'espace pilote la piste active, le clic droit bascule de l'une à
 * l'autre au même endroit du signal.
 */
@Injectable({ providedIn: 'root' })
export class Player {
  /** Tête de lecture partagée, en fraction [0, 1] du signal. */
  readonly position = signal(0);
  /** Piste que pilotent la barre d'espace et le clic droit. */
  readonly active = signal<Track>('orig');
  /** Piste en cours de lecture. */
  readonly playing = signal<Track | null>(null);
  /** Boucle en vigueur, en fractions du signal. */
  readonly loop = signal<Range | null>(null);

  /**
   * L'adresse d'une piste, telle qu'elle doit être lue maintenant : le
   * détruit change d'adresse à chaque changement des octets.
   */
  provider?: (track: Track) => string | null;
  /** Une piste n'a pas pu être lue (en-tête audio détruit, fichier indécodable). */
  onUnreadable?: (track: Track) => void;

  /**
   * Durée du signal, en secondes, telle que l'API la mesure. Les positions
   * se convertissent avec elle et non avec la durée que le navigateur lit
   * dans l'en-tête : un WAV tronqué au chargement garde l'en-tête du fichier
   * entier, et un flottant y annonce, par son chunk `fact`, toute la durée
   * d'origine. À 0, on retombe sur la durée de l'élément.
   *
   * Elle vaut pour l'original, et pour le détruit tant que le navigateur lui
   * trouve la même durée qu'à l'original : son en-tête dit la même chose.
   * Une passe sans en-tête protégé peut changer fréquence, débit ou taille ;
   * le navigateur lit alors le détruit à une autre échelle, et c'est la
   * sienne qui place la lecture sur cette piste.
   */
  duration = 0;

  private readonly tracks = new Map<Track, Loaded>();
  private raf = 0;

  /**
   * Pose une piste, prête à jouer à la position de la tête de lecture. Le
   * lecteur la lit en flux : il n'en charge que ce qu'il joue.
   */
  setTrack(track: Track, url: string): void {
    this.dispose(track);
    const el = new Audio(url);
    el.addEventListener('ended', () => {
      // Boucle qui va jusqu'au bout du fichier : le navigateur s'arrête à la
      // fin avant que la boucle n'ait vu la position franchir sa borne. On
      // relance depuis le début de la boucle au lieu de tout arrêter.
      const loop = this.loop();
      if (loop && this.tracks.get(track)?.el === el) {
        this.position.set(loop.start);
        this.applyPosition();
        el.play().then(
          () => this.startClock(),
          () => this.fail(track),
        );
        return;
      }
      this.position.set(0);
      this.applyPosition();
      if (this.playing() === track) this.playing.set(null);
    });
    // Sans ce pause(), l'élément resterait « en lecture » sans rien jouer
    el.addEventListener('error', () => {
      el.pause();
      if (this.tracks.get(track)?.el !== el) return;
      // une adresse périmée (409) : la piste a changé depuis, on recharge
      const fresh = this.provider?.(track);
      if (fresh && fresh !== url) {
        const resume = this.playing() === track;
        this.setTrack(track, fresh);
        if (resume) void this.play(track);
        return;
      }
      this.fail(track);
    });
    // la nouvelle piste rejoint la tête de lecture partagée
    el.addEventListener('loadedmetadata', () => this.applyPosition());
    // filet pour la boucle : requestAnimationFrame est suspendu en arrière-plan,
    // timeupdate continue d'arriver
    el.addEventListener('timeupdate', () => {
      if (!el.paused) this.checkLoop(track, el);
    });
    this.tracks.set(track, { url, el });
    this.applyPosition();
  }

  has(track: Track): boolean {
    return this.tracks.has(track);
  }

  /** L'adresse que lit une piste, si elle est posée. */
  url(track: Track): string | undefined {
    return this.tracks.get(track)?.url;
  }

  /** Déplace la tête de lecture : les deux pistes restent alignées. */
  seek(fraction: number): void {
    this.position.set(clamp01(fraction));
    this.applyPosition();
  }

  /** Définit, ou retire avec null, la boucle sur la zone détruite. */
  setLoop(loop: Range | null): void {
    this.loop.set(loop);
    if (loop) this.seek(loop.start);
  }

  async toggle(track: Track): Promise<void> {
    if (!(await this.ensure(track))) return;
    this.active.set(track);
    if (this.isPlaying(track)) this.pause(track);
    else await this.play(track);
  }

  /** Bascule original ↔ détruit au même endroit, en gardant la lecture en cours. */
  async swap(): Promise<void> {
    const from = this.active();
    const to: Track = from === 'orig' ? 'dest' : 'orig';
    const wasPlaying = this.isPlaying(from);
    this.pause(from);
    if (!(await this.ensure(to))) return;
    this.active.set(to);
    this.applyPosition();
    if (wasPlaying) await this.play(to);
  }

  pause(track: Track): void {
    const loaded = this.tracks.get(track);
    if (!loaded || loaded.el.paused) return;
    loaded.el.pause();
    if (this.playing() === track) this.playing.set(null);
  }

  /** La piste ne correspond plus aux octets : jetée, elle sera redemandée au besoin. */
  invalidate(track: Track): void {
    this.pause(track);
    this.dispose(track);
  }

  /** Nouveau fichier : tout repart de zéro. */
  reset(): void {
    for (const track of [...this.tracks.keys()]) this.invalidate(track);
    this.duration = 0;
    this.position.set(0);
    this.loop.set(null);
    this.active.set('orig');
    this.playing.set(null);
  }

  private async play(track: Track): Promise<void> {
    const loaded = this.tracks.get(track);
    if (!loaded) return;
    if (loaded.el.error) {
      this.fail(track);
      return;
    }
    for (const other of this.tracks.keys()) if (other !== track) this.pause(other);
    // lancer hors de la boucle ne servirait à rien : on rentre dedans
    const loop = this.loop();
    const pos = this.position();
    if (loop && (pos < loop.start || pos >= loop.end)) this.position.set(loop.start);
    this.applyPosition();
    try {
      await loaded.el.play();
    } catch {
      this.fail(track);
      return;
    }
    this.playing.set(track);
    this.startClock();
  }

  private async ensure(track: Track): Promise<boolean> {
    if (this.tracks.has(track)) return true;
    const url = this.provider?.(track);
    if (url) this.setTrack(track, url);
    return this.tracks.has(track);
  }

  private isPlaying(track: Track): boolean {
    const loaded = this.tracks.get(track);
    return !!loaded && !loaded.el.paused && !loaded.el.error;
  }

  /**
   * La durée qui convertit positions et secondes sur une piste : celle de
   * l'API, sauf pour un détruit dont l'en-tête dit autre chose que celui de
   * l'original (voir {@link duration}) ; sans durée de l'API, celle de l'élément.
   */
  private total(track: Track, el: HTMLAudioElement): number {
    if (this.duration <= 0) return el.duration;
    if (track === 'dest') {
      const original = this.tracks.get('orig')?.el.duration;
      const known = (d: number | undefined): d is number => !!d && d > 0 && Number.isFinite(d);
      if (known(original) && known(el.duration) && Math.abs(el.duration - original) > 1e-3)
        return el.duration;
    }
    return this.duration;
  }

  private applyPosition(): void {
    for (const [track, { el }] of this.tracks) {
      // durée lue : l'en-tête est chargé, on peut se placer
      if (el.duration > 0 && Number.isFinite(el.duration)) {
        try {
          el.currentTime = this.position() * this.total(track, el);
        } catch {
          // pas encore prêt : loadedmetadata réappliquera la position
        }
      }
    }
  }

  /** Ramène la lecture au début de la boucle dès que sa fin est franchie. */
  private checkLoop(track: Track, el: HTMLAudioElement): void {
    const loop = this.loop();
    const total = this.total(track, el);
    if (!loop || !total || !Number.isFinite(total)) return;
    if (el.currentTime / total < loop.end) return;
    this.position.set(loop.start);
    el.currentTime = loop.start * total;
  }

  /** La piste qui joue pilote la position, à chaque image. */
  private startClock(): void {
    if (this.raf) return;
    const tick = () => {
      const playing = [...this.tracks].find(([, t]) => !t.el.paused && t.el.duration > 0);
      if (!playing) {
        this.raf = 0;
        return;
      }
      const [track, { el }] = playing;
      this.position.set(clamp01(el.currentTime / this.total(track, el)));
      this.checkLoop(track, el);
      this.raf = requestAnimationFrame(tick);
    };
    this.raf = requestAnimationFrame(tick);
  }

  private fail(track: Track): void {
    if (this.playing() === track) this.playing.set(null);
    this.onUnreadable?.(track);
  }

  private dispose(track: Track): void {
    const loaded = this.tracks.get(track);
    if (!loaded) return;
    this.tracks.delete(track);
    loaded.el.pause();
    // sans source, l'élément lâche la connexion qu'il tenait ouverte sur le flux
    loaded.el.removeAttribute('src');
    loaded.el.load();
  }
}
