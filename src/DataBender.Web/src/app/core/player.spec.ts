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

  it('lâche le flux d’une piste invalidée', () => {
    const player = new Player();
    player.setTrack('dest', '/api/files/a/audio/current?v=1');
    const el = element(player, 'dest');

    player.invalidate('dest');

    expect(player.has('dest')).toBe(false);
    expect(el.getAttribute('src')).toBeNull();
  });
});
