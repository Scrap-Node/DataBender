# DataBender

Outil local de **databending orienté** : on charge un WAV en mémoire, on détruit
des plages d'octets de façon contrôlée (pas un random complet), on visualise en
direct la différence avec l'original et on écoute les deux versions.

**WAV PCM uniquement** — tout autre fichier est refusé au chargement avec un
message explicite.

## Lancer

Toutes les commandes ci-dessous supposent d'être à la racine du dépôt :

```bash
cd /chemin/vers/DataBender   # une fois, en début de session
```

**En navigateur**, pour développer (rechargement à chaud) :

```bash
dotnet run --project src/DataBender.App --launch-profile http
```

Puis ouvrir <http://localhost:5035>.

> Le profil `http` est important : il met `ASPNETCORE_ENVIRONMENT=Development`,
> sans quoi ASP.NET ne sert pas les *static web assets* (le CSS scoped renvoie 500).

**En fenêtre native macOS**, sans navigateur — c'est le même moteur (Blazor
Server) hébergé dans une fenêtre WKWebView plutôt que dans Safari/Chrome :

```bash
dotnet publish src/DataBender.Desktop -c Release -r osx-arm64 --self-contained
open src/DataBender.Desktop/bin/Release/net9.0/osx-arm64/publish/DataBender.app
```

(`osx-x64` pour un Mac Intel.) Une seule commande : `dotnet publish` assemble
aussi le `.app` automatiquement (cible MSBuild `BuildMacAppBundle`, voir la
section *App macOS* plus bas) — pas d'étape manuelle.

> **Premier lancement** : macOS affichera probablement *« développeur non
> identifié »*, l'app n'étant pas signée par un compte Apple Developer.
> Clic droit → *Ouvrir* (une seule fois), ou *Réglages Système → Confidentialité
> et sécurité → Ouvrir quand même*. C'est le comportement normal de Gatekeeper
> pour n'importe quelle app compilée localement, pas un bug de DataBender.

## Tests

```bash
dotnet test
```

## Direction artistique

Palette relevée au pixel sur le kit de sliders fourni : fond `#191816`, carte
`#262626`, accent `#FAA727`, liseré de carte `#3F3F3F`. Typographie **Montserrat**,
auto-hébergée (variable, subset latin, 36 Ko) — un outil local ne doit pas dépendre
du réseau pour s'afficher.

Deux règles tiennent tout l'écran :

- **l'ambre ne sert qu'à deux choses** — ce qui est actif, et ce qui est détruit.
  L'original est toujours gris. Un écran entièrement ambre veut dire qu'il ne reste
  rien d'intact.
- **le blanc chaud est réservé à la lecture** — tête de lecture et zone de boucle.
  Il ne désigne jamais une destruction.

Deux valeurs du kit ont dû être relevées pour rester lisibles : la piste inactive
des sliders (`#535353` → `#757575`, sous les 3:1 exigés pour un élément d'interface)
et le texte explicatif. Le reste est conforme à la source.

### Repli et défilement des modules

Le panneau est une colonne de modules repliables. Quand plusieurs sont ouverts en
même temps, chacun cède de la hauteur mais **défile à l'intérieur** plutôt que de
rogner son contenu ; un plancher l'empêche de se réduire à une fente inutilisable.
Le plancher est calé pour qu'à hauteur d'écran courante les quatre modules ouverts
tiennent dans la colonne : on garde alors un seul niveau de défilement. Sur un écran
très court, la colonne prend le relais en plus.

Les modules sont des `<div>` pilotés par le composant, **pas des `<details>`** :
ce dernier ne laisse pas son contenu se contraindre à la hauteur disponible — ni en
flex, ni en grid, ni par `max-height` — et le corps débordait en silence au lieu de
défiler. L'entête est un `<button aria-expanded>`, ce qui reste le motif accessible
attendu pour une section repliable.

## Architecture

| Projet | Rôle |
|---|---|
| `src/DataBender.Core` | Moteur, sans aucune dépendance UI — testable seul |
| `src/DataBender.UI` | `Home.razor` + son CSS scoped + `app.css`/`waveform.js`/la police, en Razor Class Library — consommée par les deux hôtes ci-dessous, sans rien dupliquer |
| `src/DataBender.App` | Hôte web (Blazor Interactive Server, `Sdk.Web`), ouvert dans un navigateur |
| `src/DataBender.Desktop` | Hôte natif macOS : le même Blazor Server, hébergé dans une fenêtre Photino (WKWebView) au lieu d'un navigateur |
| `tests/DataBender.Core.Tests` | Tests unitaires du moteur |

### App macOS

`DataBender.Desktop` héberge Kestrel **dans le même process** que la fenêtre
native — pas un serveur à part qu'on irait ouvrir dans un navigateur. Au
démarrage : Kestrel écoute sur `127.0.0.1:0` (port libre choisi par l'OS),
[Photino.NET](https://github.com/tryphotino/photino.NET) ouvre une fenêtre
chargeant cette URL locale, et à la fermeture de la fenêtre Kestrel s'arrête
proprement. Aucune barre d'adresse, aucun onglet, jamais de Safari lancé — la
WKWebView n'est que le moteur de rendu interne de la fenêtre.

**Pourquoi pas Photino.Blazor** (le pont "Hybrid" officiel) : il a un bug de
course non résolu en amont, `Error: There is no browser renderer with ID 3`,
qui bloque le tout premier rendu. Reproduit ici sur .NET 8 *et* 9, avec
plusieurs versions de `Microsoft.AspNetCore.Components.WebView` (9.0.1, 9.0.18,
8.0.12 — y compris la combinaison net8/WebView 8.0.12 que Photino.Blazor
déclare pourtant comme sa cible principale), et même sur une page vide sans
aucune logique applicative. Un ticket identique et toujours ouvert existe côté
MAUI : [dotnet/maui#28339](https://github.com/dotnet/maui/issues/28339). On
contourne le pont entièrement : `Photino.NET` "brut" (sans `.Blazor`) ne fait
qu'ouvrir une fenêtre sur une URL, exactement comme un navigateur — la
interactivité passe par le SignalR de Blazor Server normal, déjà éprouvé côté
web.

**Pourquoi une Razor Class Library** (`DataBender.UI`) plutôt que Desktop
référençant App directement : `@Assets[...]` (les liens CSS/JS fingerprintés)
se résout au moment de la *compilation* du projet qui définit le composant, en
fonction de *son propre* manifeste d'assets. Quand `Home.razor` vivait dans
`DataBender.App`, ces appels étaient corrects pour le web (App = l'hôte) mais
faux pour le desktop (App = une bibliothèque référencée, dont les assets sont
remappés sous `_content/DataBender.App/…`) — un chemin nu y renvoyait un 404
silencieux, laissant `window.dataBender` `undefined`. Une Razor Class Library,
que *ni* l'un *ni* l'autre hôte n'est jamais lui-même (les deux la
*consomment*, toujours de la même façon), rend cette résolution symétrique
dans les deux sens.

Piège corollaire : `MapRazorComponents<TRoot>().AddInteractiveServerRenderMode()`
découvre les pages (`@page "..."`) *uniquement* dans l'assembly de `TRoot`,
indépendamment du `<Router AdditionalAssemblies="...">` (qui, lui, ne joue que
pour la navigation *après* l'ouverture du circuit). Une fois `Home.razor`
déplacé dans `DataBender.UI`, `"/"` renvoyait un 404 brut côté web tant que
`.AddAdditionalAssemblies(typeof(Home).Assembly)` n'était pas ajouté après
`MapRazorComponents<App>()` — `"/Error"`, resté dans l'assembly d'App, servait
sans problème, ce qui a permis d'isoler le bug.

Un `@font-face { src: url('/fonts/...') }` avec un chemin **absolu** codé en
dur dans `app.css` a le même problème, invisible à `@Assets[...]` (qui ne
traite que les attributs `href`/`src` des balises, jamais les `url()` internes
au CSS) : corrigé en chemin **relatif**, qui se résout alors par rapport à
l'URL réelle du CSS lui-même, correcte sous les deux hôtes.

**Assemblage du `.app`** — `dotnet publish` seul ne produit qu'un exécutable
nu ; macOS ne le reconnaît pas comme une application sans la structure
`Contents/{Info.plist,MacOS/}`. La cible MSBuild `BuildMacAppBundle`
(`DataBender.Desktop.csproj`, déclenchée par `AfterTargets="Publish"` sur une
publication `osx-*` self-contained) appelle `bundle-mac-app.sh`, qui construit
le bundle dans un dossier temporaire puis le déplace en bloc dans le dossier de
publication — le construire *directement* dans le dossier de publication ferait
que le script se déplacerait lui-même dans lui-même. Le script est invoqué via
`sh script.sh` et non en exécution directe (`./script.sh`) : macOS a tué en
silence (`SIGKILL`) l'exécution directe d'un script tout juste créé, pendant le
développement de cette cible — passer par l'interpréteur, déjà "de confiance",
contourne le blocage.

Le `.app` produit n'est **pas signé** (pas de compte Apple Developer) : au tout
premier lancement, Gatekeeper affichera *« développeur non identifié »* — clic
droit → *Ouvrir* une fois, ou *Réglages Système → Confidentialité et sécurité*.
Comportement normal pour n'importe quelle app compilée localement.

### App Windows

Même code, aucune adaptation : `Program.cs` ne contient rien de spécifique à
une plateforme, et Photino.NET s'appuie sur **WebView2** (Edge Chromium) comme
moteur de rendu — l'équivalent Windows de WKWebView. `Photino.Native` fournit
`WebView2Loader.dll` (le chargeur), pas le runtime WebView2 complet : il est
déjà présent nativement sur Windows 11 et sur la quasi-totalité des Windows 10
(installé avec Edge / via Windows Update). Rien à embarquer côté DataBender.

```bash
dotnet publish src/DataBender.Desktop -c Release -r win-x64 --self-contained
```

(`win-arm64` pour un Windows sur ARM, type Surface.) Contrairement à macOS,
pas de structure `.app` à assembler : `bin/Release/net9.0/win-x64/publish/`
contient directement `DataBender.exe` prêt à distribuer (zipper le dossier).
La cible `BuildMacAppBundle` est explicitement limitée aux RID `osx-*`, donc
ignorée ici. `OutputType` passe à `WinExe` pour les RID `win-*`, sans quoi une
fenêtre de console s'ouvre derrière l'application.

**Contraintes de threading — la cause d'une fenêtre blanche.** Photino capture
le thread courant à la construction de `PhotinoWindow` et y démarre la boucle
de messages. WebView2, le moteur de rendu Windows, exige que ce thread soit
**STA et doté d'une pompe de messages**. Deux règles en découlent, toutes deux
respectées par l'exemple officiel
[Photino.HelloPhotino.StaticFileServer](https://github.com/tryphotino/Photino.Samples/blob/master/Photino.HelloPhotino.StaticFileServer/Program.cs) :

1. `[STAThread]` sur un `Main` **explicite** — les instructions de haut niveau
   (*top-level statements*) génèrent un `Main` MTA, impossible à annoter ;
2. **aucun `await` avant la création de la fenêtre** — la suite d'un `await`
   reprend sur un thread du pool, MTA et sans pompe de messages. D'où
   `app.Start()` (synchrone) et non `await app.StartAsync()`.

Violer l'une ou l'autre donne exactement le même symptôme : la fenêtre native
s'ouvre, mais WebView2 échoue silencieusement à s'initialiser et l'intérieur
reste **blanc**. macOS ignore `[STAThread]` et tolérait le thread du pool, donc
le bug ne se manifestait que sous Windows — d'où l'intérêt de ne pas déduire
« ça marche sur Mac » de « ça marchera partout ».

> Les binaires Windows sont **cross-compilés depuis macOS** et vérifiés au
> niveau du paquetage (`.exe` présent, sous-système PE = GUI, DLL natives
> `Photino.Native.dll` + `WebView2Loader.dll` incluses, assets identiques au
> build macOS). Il n'y a pas de machine Windows dans l'environnement de
> développement : la validation à l'exécution se fait côté utilisateur.

### Le cœur

- **`FileBuffer`** — charge le fichier en RAM avec un cap (200 Mo par défaut) et
  garde deux copies : `Original` (jamais modifiée, base de la diff et du reset) et
  `Current` (ce que la destruction modifie). Au-delà du cap le fichier est tronqué
  et l'UI le signale.
- **`OperationJournal`** — chaque passe de destruction est un `DestructionBatch`
  qui ne stocke que les plages touchées (offset + octets d'origine + nouveaux).
  L'undo/redo coûte donc la taille de la passe, **pas** celle du fichier : aucun
  snapshot complet du buffer n'est conservé.
- **`DestructionEngine`** — construit une passe à partir des options. Il ne mute
  pas le buffer lui-même ; il renvoie les écritures, que le journal applique.
- **`MediaProbe`** — parse les chunks RIFF pour connaître le format et le début du
  *payload*, ce qui permet de protéger le header. Rejette tout ce qui n'est pas du
  WAV PCM.
- **`Waveform` / `DiffMap`** — les deux visualisations (voir plus bas).
- **`Playback`** — conversions offset ↔ secondes, pré-roll et fenêtre de boucle, y
  compris les bornages. Volontairement dans le cœur plutôt que dans le composant,
  pour que les cas limites soient couverts par des tests.
- **`Fft` / `BandFilter`** — FFT radix-2 et confinement d'un signal à une bande,
  par STFT et overlap-add. La normalisation est déduite de la somme des fenêtres au
  carré, ce qui évite les bosses de gain aux extrémités.
- **`Spectrogram`** — spectrogramme quantifié sur un octet par cellule (envoyer des
  `float` ferait ~10× le volume pour un écart invisible).
- **`FrequencyScale`** — échelle logarithmique partagée par le curseur de bande et
  l'axe du spectrogramme, pour que les deux restent alignés.
- **`PcmCodec`** — lecture/écriture d'échantillons 8/16/24/32 bits, partagé par la
  waveform, le spectrogramme et le filtre.

### Orienter la destruction

Les axes sont combinables, et une **seed fixe rend le rendu exactement reproductible** :

| Axe | Effet |
|---|---|
| Zone | délimitée par deux poignées ambre qu'on glisse sur les écrans ; le reste n'est jamais touché |
| Densité | probabilité qu'un bloc donné de la zone soit détruit |
| Taille de bloc | granularité de la destruction, en octets |
| Opérateur | ce qu'on fait aux octets |
| Protection header | exclut les octets de header, garde le fichier lisible **et jouable** |
| Bande visée | les fréquences dans lesquelles la dégradation s'entend |
| Pré-roll | de combien la lecture recule avant le premier octet détruit (0–10 s) |

### Comment on « tape dans une bande de fréquences »

Les octets d'un WAV sont des échantillons temporels : il n'y a pas d'axe fréquentiel
dans lequel taper directement. Le moteur procède donc en trois temps :

1. la destruction d'octets est appliquée normalement, avec l'opérateur choisi ;
2. on isole la **dégradation seule** (signal détruit moins signal de départ) ;
3. cette dégradation est filtrée par STFT pour ne garder que la bande visée, puis
   réinjectée dans le signal de départ.

Le grain du databending est donc conservé, mais il ne s'entend que dans la bande —
le reste du spectre ressort intact. Sur tout le spectre, cette étape est court-circuitée :
la destruction d'octets sort telle quelle, sans aller-retour FFT inutile.

Le filtrage est fait par tranches : les tableaux de `float` coûtent 8 octets par
échantillon, donc traiter 200 Mo d'un coup ferait exploser la RAM.

Effet de bord assumé : un opérateur qui se comporte comme une transformation
linéaire (XOR `0xFF` ≈ inversion de signe) ne crée pas de nouvelles fréquences. Sur
un signal simple, il change la phase de la bande visée sans changer son amplitude —
audible, mais invisible sur un spectrogramme. Les opérateurs `Zéro`, `Répétition`
et `Écho` donnent des résultats bien plus francs.

Opérateurs disponibles :

- `Zero` — met à zéro (trous/silences)
- `Fixed` — remplace par une valeur constante
- `Xor` — XOR avec un masque ; **involutif**, donc réappliquer la même passe restaure
- `BitShift` — rotation de bits sur chaque octet
- `Reverse` — inverse l'ordre des octets du bloc
- `ShiftBlock` — recopie des octets pris plus tôt (écho / traînée)
- `DuplicateBlock` — répète un petit motif du bloc (texture accrochée)

### Visualisation et écoute

- **Waveform** — original et détruit sur deux canvas empilés, volontairement pas
  superposés : une enveloppe qui grossit masquerait l'autre.
- **Zone** — deux barres jaunes traversent les deux courbes d'un seul tenant ; ce
  qui est hors zone est assombri. Les glisser met à jour l'état serveur en direct.
- **Diff octet** — fraction d'octets réellement modifiés par colonne. C'est une
  mesure exacte, pas une comparaison d'enveloppes (qui sature vite et sous-estime
  les gros changements).
- **Lecture** — un bouton ▶ par courbe. Lancer une courbe met l'autre en pause :
  on compare, on ne superpose pas.
- **Tête de lecture** — partagée par les deux courbes, pour que l'A/B reparte
  toujours du même endroit. Un clic sur une courbe (ailleurs que sur les barres
  jaunes) la repositionne.
- **Pré-roll** — après chaque destruction, la tête se replace automatiquement le
  délai choisi *avant le premier octet réellement détruit*, pour entendre la
  transition propre → glitch. Jamais avant le début du fichier : si la destruction
  commence plus tôt que le pré-roll, on démarre à 0.
- **Spectrogramme** du signal détruit, en échelle log. C'est là qu'on voit la bande
  réellement touchée, et donc là que les repères horizontaux ont un sens.
- **Repères de bande** (case à cocher) — deux barres horizontales sur le
  spectrogramme, aux limites de la bande visée ; le spectre hors bande est voilé.
- **Boucle** (case à cocher) — rejoue en continu du pré-roll jusqu'à la fin de la
  destruction, matérialisée par la zone bleue en pointillés. La boucle est élargie
  si la destruction est trop courte pour être entendue, et bornée à la fin du
  fichier. Elle est surveillée à la fois par `requestAnimationFrame` et par
  `timeupdate` : le premier est suspendu quand l'onglet passe en arrière-plan,
  le second continue d'arriver.

Si le header a été détruit (protection décochée), le navigateur ne peut plus
décoder l'audio : l'app le dit explicitement au lieu de rester muette.

### Zoom temporel

La molette zoome **autour du point sous le curseur**, qui ne bouge pas pendant
l'opération. `maj`+molette fait défiler, la mini-carte en haut situe la fenêtre dans
le fichier et se glisse pour naviguer, et quatre boutons couvrent le reste : `–`,
`+`, `Zone` (cadrer sur la sélection) et `Tout`.

Ce n'est pas un agrandissement d'image : **les enveloppes, le spectrogramme et la
piste de diff sont recalculés sur la fenêtre visible**. Les mêmes 1600 colonnes
couvrent moins de temps, donc du détail réel apparaît — à fort grossissement, un
bucket finit par tenir un seul échantillon et on voit l'onde elle-même, pas son
enveloppe.

Deux conséquences dans le code :

- La zone ciblée est passée de pourcents entiers à des **fractions**. À 1 % près, le
  pas minimal valait 100 ms sur un fichier de 10 s — inutilisable dès qu'on zoome.
- La part de fichier modifiée est recalculée seulement quand les octets changent,
  pas à chaque cran de zoom : la mesurer suppose de relire tout le buffer.

`ViewWindow` stocke son `Span` au lieu de le déduire de `End - Start` : sur une
fenêtre étroite en fin de fichier, la soustraction perd assez de bits pour repasser
sous le minimum et faire dériver le zoom.

Les repères qui sortent du cadre (poignées, tête de lecture) sont masqués plutôt que
collés au bord, où ils indiqueraient une position fausse.

### Raccourcis

| Geste | Effet |
|---|---|
| `espace` | play/pause de la **piste active** (l'original au départ) |
| `clic droit` sur la visualisation | bascule original ↔ détruit |
| `clic gauche` sur une courbe | pose la tête de lecture |
| `molette` sur un écran | zoome autour du curseur |
| `maj`+`molette` | fait défiler la fenêtre visible |

Le clic droit garde la position et l'état de lecture : basculer en pleine lecture
enchaîne sur l'autre version au même endroit du signal — c'est ce qui rend la
différence audible immédiatement. La piste active est signalée par un liseré bleu
et un badge ; l'autre est estompée.

L'espace n'est pas capté quand le focus est dans un champ de saisie (seed), pour
ne pas gêner la frappe.

Pour que le basculement soit instantané, la piste détruite est préchargée après
chaque passe — mais seulement sous 64 Mo. Au-delà, elle est récupérée à la demande
au premier basculement, plutôt que de transférer des dizaines de Mo à chaque passe.

## Pièges connus

- **Culture et `<input>` Blazor** — les inputs sont parsés avec la culture
  courante. En `fr-FR`, `"0.5"` n'est pas un `double` valide et la liaison échoue
  *en silence* (le slider bouge, l'état serveur non). Toute l'UI n'utilise donc que
  des `int` (pourcentages), convertis au moment d'appliquer la passe.
- **Cap RAM** — les offsets sont des `int`. Le cap doit rester < 2 Go. Pour aller
  au-delà (vidéo), il faudra passer en memory-map / fenêtre glissante.

## État

Fait : moteur + journal undo/redo, destruction orientée en temps **et en fréquence**,
zone à la souris, waveform, spectrogramme, diff octet, lecture des deux versions avec
tête partagée, pré-roll, boucle sur la zone détruite, A/B au clavier et à la souris,
export, **app native macOS** (même moteur, sans navigateur).

Pas encore fait : repères de bande déplaçables directement sur le spectrogramme
(aujourd'hui ils suivent les curseurs), opérateurs travaillant directement dans
le domaine fréquentiel, et assemblage du `.app` macOS automatisé dans le build
(fait à la main pour l'instant — voir *App macOS* plus haut).
