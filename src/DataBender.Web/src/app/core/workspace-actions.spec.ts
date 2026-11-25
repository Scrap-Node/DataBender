import { TestBed } from '@angular/core/testing';
import {
  DataBenderApi,
  type FileInfo,
  type History,
  type PassResult,
  type StepResult,
  type ViewData,
} from './api';
import { Player } from './player';
import { Workspace } from './workspace';

function history(over: Partial<History> = {}): History {
  return {
    passes: 0,
    canUndo: false,
    canRedo: false,
    totalChanged: 0,
    changedPct: 0,
    version: 0,
    mergedPasses: 0,
    ...over,
  };
}

function info(id: string, h: History): FileInfo {
  return {
    id,
    fileName: `${id}.wav`,
    length: 1000,
    truncated: false,
    maxMb: 200,
    format: { sampleRate: 48000, channels: 1, bitsPerSample: 16 },
    durationSeconds: 10,
    payloadStart: 44,
    nyquist: 24000,
    minViewSpan: 1e-4,
    overview: { min: [0], max: [0] },
    history: h,
  };
}

const view: ViewData = {
  start: 0,
  end: 1,
  original: { min: [0], max: [0] },
  current: { min: [0], max: [0] },
  diff: [0],
  spectro: { cells: '', columns: 1, rows: 1 },
};

/** Une API dont la passe et l'annulation se règlent à la main. */
function fakeApi() {
  let resolvePass!: (r: PassResult) => void;
  let resolveStep!: (r: StepResult) => void;
  const api = {
    pass: () => new Promise<PassResult>((r) => (resolvePass = r)),
    step: () => new Promise<StepResult>((r) => (resolveStep = r)),
    upload: () => Promise.resolve(info('b', history())),
    view: () => Promise.resolve(view),
    remove: () => Promise.resolve(),
    audioUrl: (id: string, kind: string, v?: number) =>
      `/api/files/${id}/audio/${kind}${v === undefined ? '' : `?v=${v}`}`,
  };
  return { api, pass: (r: PassResult) => resolvePass(r), step: (r: StepResult) => resolveStep(r) };
}

describe('Workspace : un autre fichier chargé pendant une opération', () => {
  let ws: Workspace;
  let player: Player;
  let fake: ReturnType<typeof fakeApi>;

  beforeEach(() => {
    vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => undefined);
    vi.spyOn(HTMLMediaElement.prototype, 'load').mockImplementation(() => undefined);
    fake = fakeApi();
    TestBed.configureTestingModule({ providers: [{ provide: DataBenderApi, useValue: fake.api }] });
    ws = TestBed.inject(Workspace);
    player = TestBed.inject(Player);
    ws.file.set(info('a', history({ passes: 2, canUndo: true, totalChanged: 64, version: 2 })));
    ws.history.set(ws.file()!.history);
  });

  afterEach(() => vi.restoreAllMocks());

  it('n’applique pas au nouveau fichier le résultat d’une passe sur l’ancien', async () => {
    const pass = ws.applyPass();
    await ws.load(new File([new Uint8Array(8)], 'b.wav'));
    expect(ws.file()?.id).toBe('b');

    // la passe longue de A finit après coup
    fake.pass({
      applied: true,
      label: 'Xor',
      editCount: 3,
      bytesChanged: 192,
      loop: { start: 0.4, end: 0.6 },
      seek: 0.4,
      seekSeconds: 4,
      history: history({ passes: 3, canUndo: true, totalChanged: 256, version: 3 }),
    });
    await pass;

    expect(ws.history()).toEqual(history());
    expect(ws.canReset()).toBe(false);
    expect(ws.loopWindow()).toBeNull();
    expect(player.position()).toBe(0);
    expect(player.has('dest')).toBe(false);
    expect(ws.status()).toBe('Fichier chargé.');
    expect(ws.busy()).toBe(false);
  });

  it('n’applique pas au nouveau fichier le résultat d’une annulation sur l’ancien', async () => {
    const undo = ws.undo();
    await ws.load(new File([new Uint8Array(8)], 'b.wav'));

    fake.step({
      changed: true,
      label: 'Xor',
      history: history({ passes: 1, canUndo: true, canRedo: true, version: 3 }),
    });
    await undo;

    expect(ws.history()).toEqual(history());
    expect(ws.status()).toBe('Fichier chargé.');
  });
});
