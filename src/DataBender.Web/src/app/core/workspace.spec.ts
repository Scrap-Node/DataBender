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
