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
  /**
   * Passes fusionnées au-delà de 20 : toujours appliquées, elles ne
   * s'annulent plus une à une, mais le retour à l'original les efface.
   */
  mergedPasses: number;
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

/**
 * Ce que produit l'export : `repaired`, lisible partout (en-tête de
 * l'original, tailles justes, flottants bornés), ou `raw`, les octets tels quels.
 */
export type ExportKind = 'repaired' | 'raw';

/** Ce que sait faire l'hôte : l'application native a un « Enregistrer sous ». */
export interface HostInfo {
  saveDialog: boolean;
}

/** Résultat d'un « Enregistrer sous » : ni nom ni chemin si l'utilisateur a annulé. */
export interface Saved {
  saved: boolean;
  fileName: string | null;
  path: string | null;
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

  /** Les rendus d'une fenêtre. Abandonnée par `signal`, la requête s'arrête aussi côté serveur. */
  view(id: string, start: number, end: number, signal?: AbortSignal): Promise<ViewData> {
    return this.json(`/api/files/${id}/view?start=${start}&end=${end}`, { signal });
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

  /**
   * L'adresse d'une piste, que le lecteur lit en flux par requêtes de plage :
   * ni le serveur ni la WebView n'en font de copie complète. Le détruit porte
   * la version de l'état courant ; périmée, le serveur répond 409.
   */
  audioUrl(id: string, kind: 'original' | 'current', version?: number): string {
    const url = `/api/files/${id}/audio/${kind}`;
    return kind === 'current' && version !== undefined ? `${url}?v=${version}` : url;
  }

  host(): Promise<HostInfo> {
    return this.json('/api/host');
  }

  /**
   * L'adresse de l'export, à télécharger par le navigateur lui-même : le
   * serveur l'écrit en flux et le nomme (Content-Disposition), sans passer
   * par un Blob en mémoire.
   */
  exportUrl(id: string, kind: ExportKind): string {
    return `/api/files/${id}/export?format=${kind}`;
  }

  /** « Enregistrer sous », dans l'application native : le serveur ouvre le dialogue et écrit le fichier. */
  saveAs(id: string, kind: ExportKind): Promise<Saved> {
    return this.json(`/api/files/${id}/export/save?format=${kind}`, { method: 'POST' });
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
