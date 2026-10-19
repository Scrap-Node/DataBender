import { Injectable } from '@angular/core';

/** Les opérateurs de destruction, tels que l'API les nomme. */
export type Operator =
  'Zero' | 'Fixed' | 'Xor' | 'BitShift' | 'Reverse' | 'ShiftBlock' | 'DuplicateBlock';

export interface Limits {
  defaultMaxMb: number;
  maxMbCeiling: number;
}

/** Enveloppe d'une forme d'onde : un min et un max par colonne, dans [-1, 1]. */
export interface Wave {
  min: number[];
  max: number[];
}

/** État du journal, renvoyé après chaque changement des octets. */
export interface History {
  passes: number;
  canUndo: boolean;
  canRedo: boolean;
  totalChanged: number;
  changedPct: number;
  /** Avance à chaque changement de l'état courant. */
  version: number;
}

export interface FileInfo {
  id: string;
  fileName: string;
  length: number;
  truncated: boolean;
  maxMb: number;
  format: { sampleRate: number; channels: number; bitsPerSample: number };
  durationSeconds: number;
  payloadStart: number;
  nyquist: number;
  minViewSpan: number;
  overview: Wave;
  history: History;
}

/** Ce qu'il faut pour dessiner une fenêtre de temps. */
export interface ViewData {
  start: number;
  end: number;
  original: Wave;
  current: Wave;
  diff: number[];
  /** `cells` : colonnes × lignes en base64, une intensité 0-255 par case, ligne 0 = grave. */
  spectro: { cells: string; columns: number; rows: number };
}

export interface PassRequest {
  operator: Operator;
  density: number;
  blockSize: number;
  xorMask: number;
  fixedValue: number;
  bitRotate: number;
  maxShiftBlocks: number;
  seed: number | null;
  protectHeader: boolean;
  regionStart: number;
  regionEnd: number;
  bandLowHz: number;
  bandHighHz: number;
  preRollSeconds: number;
}

export interface Range {
  start: number;
  end: number;
}

export interface PassResult {
  applied: boolean;
  label: string | null;
  editCount: number;
  bytesChanged: number;
  loop: Range | null;
  seek: number;
  seekSeconds: number;
  history: History;
}

export interface StepResult {
  changed: boolean;
  label: string | null;
  history: History;
}

/** Erreur rendue par l'API, avec son message en clair. */
export class ApiError extends Error {}

/**
 * Le client de l'API de DataBender. Tout ce qui touche aux octets se passe
 * côté serveur ; le front ne reçoit que de quoi dessiner et écouter.
 */
@Injectable({ providedIn: 'root' })
export class DataBenderApi {
  limits(): Promise<Limits> {
    return this.json('/api/limits');
  }

  /**
   * Envoie le fichier, coupé au cap : le serveur n'en garderait pas plus, et
   * un envoi qu'il cesserait de lire en route casserait la connexion. La
   * taille réelle part dans un en-tête, pour signaler la troncature.
   */
  upload(file: File, maxMb: number): Promise<FileInfo> {
    const cap = maxMb * 1024 * 1024;
    return this.json(`/api/files?maxMb=${maxMb}`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/octet-stream',
        'X-File-Name': encodeURIComponent(file.name),
        'X-File-Size': String(file.size),
      },
      body: file.size > cap ? file.slice(0, cap) : file,
    });
  }

  view(id: string, start: number, end: number): Promise<ViewData> {
    return this.json(`/api/files/${id}/view?start=${start}&end=${end}`);
  }

  pass(id: string, request: PassRequest): Promise<PassResult> {
    return this.json(`/api/files/${id}/passes`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    });
  }

  step(id: string, step: 'undo' | 'redo' | 'reset'): Promise<StepResult> {
    return this.json(`/api/files/${id}/${step}`, { method: 'POST' });
  }

  /** Le WAV complet : gardé en entier, il se lit à n'importe quelle position. */
  async audio(id: string, kind: 'original' | 'current'): Promise<Blob> {
    return (await this.request(`/api/files/${id}/audio/${kind}`)).blob();
  }

  /** L'état courant, sous le nom proposé par le serveur. */
  async exportFile(id: string): Promise<{ blob: Blob; name: string }> {
    const response = await this.request(`/api/files/${id}/export`);
    const disposition = response.headers.get('Content-Disposition') ?? '';
    const encoded = /filename\*=UTF-8''([^;]+)/i.exec(disposition)?.[1];
    const plain = /filename="?([^";]+)"?/i.exec(disposition)?.[1];
    const name = encoded ? decodeURIComponent(encoded) : (plain ?? 'databent.wav');
    return { blob: await response.blob(), name };
  }

  async remove(id: string): Promise<void> {
    await fetch(`/api/files/${id}`, { method: 'DELETE' }).catch(() => undefined);
  }

  private async json<T>(url: string, init?: RequestInit): Promise<T> {
    return (await this.request(url, init)).json() as Promise<T>;
  }

  private async request(url: string, init?: RequestInit): Promise<Response> {
    let response: Response;
    try {
      response = await fetch(url, init);
    } catch {
      throw new ApiError('Le serveur ne répond pas.');
    }
    if (response.ok) return response;
    // Les erreurs de l'API sont des ProblemDetails : leur « detail » se lit tel quel
    const problem = (await response.json().catch(() => null)) as { detail?: string } | null;
    throw new ApiError(problem?.detail ?? `Erreur ${response.status}.`);
  }
}
