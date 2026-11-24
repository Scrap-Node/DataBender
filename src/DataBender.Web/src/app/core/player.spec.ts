import { Player, type Track } from './player';

/** L'élément audio d'une piste : jsdom ne joue rien, on lui fait seulement émettre ses évènements. */
function element(player: Player, track: Track): HTMLAudioElement {
  const tracks = (player as unknown as { tracks: Map<Track, { el: HTMLAudioElement }> }).tracks;
  return tracks.get(track)!.el;
}

describe('Player', () => {
  beforeEach(() => {
    vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => undefined);
    vi.spyOn(HTMLMediaElement.prototype, 'load').mockImplementation(() => undefined);
    vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(() => Promise.resolve());
  });

  afterEach(() => vi.restoreAllMocks());

  it('lit une piste par son adresse, sans la télécharger en entier', () => {
    const player = new Player();
    player.setTrack('orig', '/api/files/a/audio/original');

    expect(player.url('orig')).toBe('/api/files/a/audio/original');
    expect(element(player, 'orig').src).toContain('/api/files/a/audio/original');
  });

  it('recharge une piste dont l’adresse est périmée au lieu de la déclarer illisible', () => {
    const player = new Player();
    let version = 1;
    player.provider = () => `/api/files/a/audio/current?v=${version}`;
    const unreadable = vi.fn();
    player.onUnreadable = unreadable;
    player.setTrack('dest', player.provider('dest')!);

    // une passe plus tard, le serveur répond 409 à l'ancienne version
    version = 2;
    element(player, 'dest').dispatchEvent(new Event('error'));

    expect(player.url('dest')).toBe('/api/files/a/audio/current?v=2');
    expect(unreadable).not.toHaveBeenCalled();
  });

  it('déclare illisible une piste qui échoue à son adresse à jour', () => {
    const player = new Player();
    player.provider = () => '/api/files/a/audio/current?v=1';
    const unreadable = vi.fn();
    player.onUnreadable = unreadable;
    player.setTrack('dest', player.provider('dest')!);

    element(player, 'dest').dispatchEvent(new Event('error'));

    expect(unreadable).toHaveBeenCalledWith('dest');
  });

  it('se place avec la durée de l’API, pas avec celle que l’en-tête annonce', () => {
    // WAV flottant tronqué au chargement : son chunk « fact » annonce 10 s, il en reste 2,73
    const player = new Player();
    player.duration = 2.73;
    player.setTrack('orig', '/api/files/a/audio/original');
    const el = element(player, 'orig');
    Object.defineProperty(el, 'duration', { configurable: true, get: () => 10 });

    player.seek(0.5);
    expect(el.currentTime).toBeCloseTo(1.365, 6);

    // la boucle se referme sur la même échelle
    player.setLoop({ start: 0.2, end: 0.6 });
    expect(el.currentTime).toBeCloseTo(0.546, 6);
    el.currentTime = 0.6 * 2.73;
    Object.defineProperty(el, 'paused', { configurable: true, get: () => false });
    el.dispatchEvent(new Event('timeupdate'));
    expect(player.position()).toBe(0.2);
    expect(el.currentTime).toBeCloseTo(0.546, 6);
  });

  it('retombe sur la durée de l’élément sans durée connue', () => {
    const player = new Player();
    player.setTrack('orig', '/api/files/a/audio/original');
    const el = element(player, 'orig');
    Object.defineProperty(el, 'duration', { configurable: true, get: () => 10 });

    player.seek(0.25);
    expect(el.currentTime).toBeCloseTo(2.5, 6);
  });

  it('lâche le flux d’une piste invalidée', () => {
    const player = new Player();
    player.setTrack('dest', '/api/files/a/audio/current?v=1');
    const el = element(player, 'dest');

    player.invalidate('dest');

    expect(player.has('dest')).toBe(false);
    expect(el.getAttribute('src')).toBeNull();
  });
});
