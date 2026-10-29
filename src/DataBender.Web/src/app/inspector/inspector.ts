import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapCallout,
  ScrapChoice,
  ScrapDisclosure,
  ScrapDropzone,
  ScrapIcon,
  ScrapIconButton,
  ScrapKbd,
  ScrapNumberField,
  ScrapOption,
  ScrapPanel,
  ScrapProp,
  ScrapProps,
  ScrapRangeSlider,
  ScrapSelect,
  ScrapSlider,
  ScrapSwitch,
} from '@scrapnode/scrap-ui';
import type { Operator } from '../core/api';
import { formatHz, sliderToHz } from '../core/frequency-scale';
import { formatBytes, formatHex, formatSeconds, formatStamp } from '../core/format';
import { Workspace } from '../core/workspace';

const TENTHS = new Intl.NumberFormat('fr-FR', {
  minimumFractionDigits: 1,
  maximumFractionDigits: 1,
});

/**
 * L'inspecteur : la source, la destruction, le ciblage et l'écoute, puis les
 * actions. Tous les réglages vivent dans l'espace de travail ; ce composant
 * ne fait que les présenter.
 */
@Component({
  selector: 'db-inspector',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    ScrapButton,
    ScrapCallout,
    ScrapChoice,
    ScrapDisclosure,
    ScrapDropzone,
    ScrapIcon,
    ScrapIconButton,
    ScrapKbd,
    ScrapNumberField,
    ScrapOption,
    ScrapPanel,
    ScrapProp,
    ScrapProps,
    ScrapRangeSlider,
    ScrapSelect,
    ScrapSlider,
    ScrapSwitch,
  ],
  templateUrl: './inspector.html',
  styleUrl: './inspector.scss',
})
export class Inspector {
  protected readonly ws = inject(Workspace);

  protected readonly operators: { value: Operator; label: string }[] = [
    { value: 'Zero', label: 'Zéro (trous)' },
    { value: 'Fixed', label: 'Valeur fixe' },
    { value: 'Xor', label: 'XOR (bruit réversible)' },
    { value: 'BitShift', label: 'Rotation de bits' },
    { value: 'Reverse', label: 'Inversion du bloc' },
    { value: 'ShiftBlock', label: 'Écho / traînée' },
    { value: 'DuplicateBlock', label: 'Répétition de motif' },
  ];

  protected readonly hex = formatHex;
  protected readonly tenths = (v: number) => TENTHS.format(v / 10);
  /** Position du curseur de bande → fréquence, à l'échelle du fichier chargé. */
  protected readonly hertz = (v: number) => formatHz(sliderToHz(v, this.ws.nyquist()));

  protected readonly size = computed(() => formatBytes(this.ws.file()?.length ?? 0));
  protected readonly duration = computed(() => formatSeconds(this.ws.totalSeconds()));
  protected readonly formatLabel = computed(() => {
    const f = this.ws.file()?.format;
    return f ? `${f.sampleRate}\u00a0Hz, ${f.channels}\u00a0ch, ${f.bitsPerSample}\u00a0bits` : '';
  });
  protected readonly zoneLabel = computed(() => {
    const total = this.ws.totalSeconds();
    const span = this.ws.shown().span;
    return `${formatStamp(this.ws.regionLo(), total, span)} à ${formatStamp(this.ws.regionHi(), total, span)}`;
  });

  protected onFiles(files: File[]): void {
    if (files[0]) void this.ws.load(files[0]);
  }

  protected onRejected(): void {
    this.ws.error.set('Seul le WAV est accepté.');
  }

  protected checked(event: Event): boolean {
    return (event.target as HTMLInputElement).checked;
  }
}
