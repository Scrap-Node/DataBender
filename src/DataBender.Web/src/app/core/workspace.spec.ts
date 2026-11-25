import { TestBed } from '@angular/core/testing';
import { DataBenderApi, type FileInfo, type ViewData } from './api';
import { ViewWindow } from './view-window';
import { VIEW_SETTLE_MS, Workspace } from './workspace';

interface Call {
  start: number;
  end: number;
  signal?: AbortSignal;
  resolve: (data: ViewData) => void;
}

/** Une API dont on règle chaque vue à la main. */
function fakeApi() {
  const calls: Call[] = [];
  const api = {
    view: (_id: string, start: number, end: number, signal?: AbortSignal) =>
      new Promise<ViewData>((resolve, reject) => {
        calls.push({ start, end, signal, resolve });
        signal?.addEventListener('abort', () =>
          reject(new DOMException('abandonnée', 'AbortError')),
        );
      }),
  };
  return { api, calls };
}

function view(start: number, end: number): ViewData {
  const wave = { min: [0], max: [0] };
  return {
    start,
    end,
    original: wave,
    current: wave,
    diff: [0],
    spectro: { cells: '', columns: 1, rows: 1 },
  };
}

describe('Workspace : vues', () => {
  let ws: Workspace;
  let calls: Call[];

  beforeEach(() => {
    vi.useFakeTimers();
    const fake = fakeApi();
    calls = fake.calls;
    TestBed.configureTestingModule({ providers: [{ provide: DataBenderApi, useValue: fake.api }] });
    ws = TestBed.inject(Workspace);
    ws.file.set({ id: 'f', minViewSpan: 1e-4 } as FileInfo);
  });

  afterEach(() => vi.useRealTimers());

  const flush = () => vi.advanceTimersByTimeAsync(0);

  it('affiche les vues en route pendant le geste, puis la dernière', async () => {
    ws.setView(new ViewWindow(0, 0.5));
    await flush();
    ws.setView(new ViewWindow(0, 0.4));
    ws.setView(new ViewWindow(0, 0.3));
    await vi.advanceTimersByTimeAsync(VIEW_SETTLE_MS / 2);

    // le geste continue : la première vue n'est pas abandonnée, elle s'affiche
    expect(calls[0].signal?.aborted).toBe(false);
    calls[0].resolve(view(0, 0.5));
    await flush();
    expect(ws.shown().span).toBe(0.5);

    // une seule requête pour les deux crans suivants : la dernière fenêtre
    expect(calls).toHaveLength(2);
    expect(calls[1].end).toBe(0.3);
    calls[1].resolve(view(0, 0.3));
    await flush();
    expect(ws.shown().span).toBe(0.3);
  });

  it('abandonne une vue dépassée une fois le geste fini', async () => {
    ws.setView(new ViewWindow(0, 0.5));
    await flush();
    ws.setView(new ViewWindow(0, 0.2));
    await vi.advanceTimersByTimeAsync(VIEW_SETTLE_MS + 1);

    expect(calls[0].signal?.aborted).toBe(true);
    expect(calls).toHaveLength(2);
    expect(calls[1].end).toBe(0.2);
    calls[1].resolve(view(0, 0.2));
    await flush();
    expect(ws.shown().span).toBe(0.2);
    expect(ws.status()).toBe('Prêt.');
  });

  it('n’abandonne jamais la vue de la dernière fenêtre demandée', async () => {
    ws.setView(new ViewWindow(0, 0.5));
    await flush();
    ws.setView(new ViewWindow(0, 0.2));
    calls[0].resolve(view(0, 0.5));
    await flush();

    // la vue de la dernière fenêtre est partie avant que le délai n'expire
    await vi.advanceTimersByTimeAsync(VIEW_SETTLE_MS * 3);
    expect(calls).toHaveLength(2);
    expect(calls[1].signal?.aborted).toBe(false);
  });
});

/**
 * Un geste à la molette contre une API dont chaque vue dure ce qu'on lui
 * dit. Avec `honorAbort` à faux, l'API ignore les abandons : c'est le
 * comportement d'avant, où toute vue lancée finit par s'afficher.
 */
async function gesture(gaps: number[], durations: number[], honorAbort: boolean) {
  const shown: { at: number; end: number }[] = [];
  let aborted = 0;
  let next = 0;
  const api = {
    view: (_id: string, start: number, end: number, signal?: AbortSignal) =>
      new Promise<ViewData>((resolve, reject) => {
        const timer = setTimeout(
          () => resolve(view(start, end)),
          durations[next++ % durations.length],
        );
        if (honorAbort)
          signal?.addEventListener('abort', () => {
            aborted++;
            clearTimeout(timer);
            reject(new DOMException('abandonnée', 'AbortError'));
          });
      }),
  };
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [{ provide: DataBenderApi, useValue: api }] });
  const ws = TestBed.inject(Workspace);
  ws.file.set({ id: 'f', minViewSpan: 1e-4 } as FileInfo);
  const set = ws.data.set.bind(ws.data);
  ws.data.set = (d) => {
    if (d) shown.push({ at: Date.now(), end: d.end });
    set(d);
  };
  const t0 = Date.now();
  let end = 1;
  for (const gap of gaps) {
    end *= 0.9;
    ws.setView(new ViewWindow(0, end));
    await vi.advanceTimersByTimeAsync(gap);
  }
  const gestureEnd = Date.now() - t0;
  await vi.advanceTimersByTimeAsync(5000);
  const last = shown.at(-1)!;
  return {
    during: shown.filter((s) => s.at - t0 <= gestureEnd).length,
    aborted,
    finalAfter: last.at - t0 - gestureEnd,
    finalEnd: last.end,
    lastAsked: end,
  };
}

describe('Workspace : abandon des vues selon le geste', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  // des vues de 265 à 394 ms, comme une vue dézoomée de 256 Mio
  const durations = [330, 265, 394, 300, 360, 280, 390, 310, 270, 350, 385, 295];

  it('affiche au moins autant de vues qu’avant pendant un geste lent', async () => {
    // un cran toutes les 100 à 250 ms pendant 3 s
    const gaps = [
      150, 250, 100, 200, 120, 250, 180, 100, 230, 140, 250, 110, 210, 160, 240, 130, 190, 250,
    ];
    const before = await gesture(gaps, durations, false);
    const now = await gesture(gaps, durations, true);

    expect(now.during).toBeGreaterThan(0);
    expect(now.during).toBeGreaterThanOrEqual(before.during);
    expect(now.finalEnd).toBeCloseTo(now.lastAsked, 12);
  });

  it('abandonne la vue dépassée à la fin d’un geste rapide', async () => {
    // un cran toutes les 16 ms pendant un peu plus d'une seconde, puis plus rien : le geste
    // s'arrête juste après le départ d'une vue, qui ne verra pas la dernière fenêtre
    const gaps = Array<number>(66).fill(16);
    const before = await gesture(gaps, durations, false);
    const now = await gesture(gaps, durations, true);

    expect(now.aborted).toBeGreaterThan(0);
    expect(now.finalEnd).toBeCloseTo(now.lastAsked, 12);
    // la dernière fenêtre arrive plus tôt qu'en attendant la vue dépassée
    expect(now.finalAfter).toBeLessThan(before.finalAfter);
  });
});
