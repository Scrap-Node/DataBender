import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import {
  ScrapButton,
  ScrapIcon,
  ScrapShell,
  ScrapShellAside,
  ScrapShellBrand,
  ScrapShellHead,
  ScrapShellMain,
  ScrapShellStatus,
  ScrapStatusItem,
  ScrapStatusSpacer,
  ScrapStatusbar,
  ScrapThemeToggle,
} from '@scrap-node/scrap-ui';
import { formatBytes } from './core/format';
import { Player } from './core/player';
import { Workspace } from './core/workspace';
import { Inspector } from './inspector/inspector';
import { Stage } from './stage/stage';

/**
 * La coquille de DataBender : la marque et le fichier en haut, la scène au
 * centre, l'inspecteur à droite, la barre d'état en bas.
 */
@Component({
  selector: 'db-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    Inspector,
    ScrapButton,
    ScrapIcon,
    ScrapShell,
    ScrapShellAside,
    ScrapShellBrand,
    ScrapShellHead,
    ScrapShellMain,
    ScrapShellStatus,
    ScrapStatusItem,
    ScrapStatusSpacer,
    ScrapStatusbar,
    ScrapThemeToggle,
    Stage,
  ],
  templateUrl: './app.html',
  styleUrl: './app.scss',
  host: { '(document:keydown)': 'onKeydown($event)' },
})
export class App {
  protected readonly ws = inject(Workspace);
  private readonly player = inject(Player);

  protected readonly formatLabel = computed(() => {
    const f = this.ws.file()?.format;
    return f ? `${f.sampleRate}\u00a0Hz, ${f.channels}\u00a0ch, ${f.bitsPerSample}\u00a0bits` : '';
  });
  protected readonly changed = computed(() => formatBytes(this.ws.history()?.totalChanged ?? 0));

  constructor() {
    void this.ws.init();
  }

  /** Espace : lecture ou pause de la voie active. */
  protected onKeydown(event: KeyboardEvent): void {
    if (event.code !== 'Space' && event.key !== ' ') return;
    if (!this.ws.file()) return;
    const t = event.target as HTMLElement | null;
    // ne pas voler l'espace à une saisie, à une liste, ni à l'entête d'un
    // accordéon, où il sert à replier et déplier
    if (
      t?.isContentEditable ||
      t?.closest('textarea, select, summary, [role="listbox"], [role="option"]')
    )
      return;
    if (t instanceof HTMLInputElement && t.type !== 'range' && t.type !== 'checkbox') return;
    // ni défilement de page, ni activation du bouton qui a le focus
    event.preventDefault();
    void this.player.toggle(this.player.active());
  }
}
