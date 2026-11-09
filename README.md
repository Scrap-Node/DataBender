# DataBender

Outil local de **databending orienté** : on charge un WAV en mémoire, on détruit
des plages d'octets de façon contrôlée (pas un random complet), on visualise en
direct la différence avec l'original et on écoute les deux versions.

**WAV PCM uniquement** — tout autre fichier est refusé au chargement avec un
message explicite.

## Lancer

Il faut le SDK .NET 9 et **Node.js** (version LTS) : la compilation construit aussi
le front Angular (`npm ci` au premier passage, puis `ng build`). Toutes les
commandes ci-dessous supposent d'être à la racine du dépôt.

**En navigateur** :

```bash
dotnet run --project src/DataBender.WebHost --launch-profile http
```

Puis ouvrir <http://localhost:5035>.

**Pour travailler le front** avec rechargement à chaud, l'API tourne à côté et
`ng serve` lui renvoie les appels `/api` :

```bash
dotnet run --project src/DataBender.WebHost --launch-profile http -p:SkipWebBuild=true
cd src/DataBender.Web && npm start   # http://localhost:4200
```

`-p:SkipWebBuild=true` saute la compilation du front, pour travailler sur l'API
seule.

**En fenêtre native macOS**, sans navigateur : le même serveur, hébergé dans une
fenêtre WKWebView plutôt que dans Safari ou Chrome.

```bash
dotnet publish src/DataBender.Desktop -c Release -r osx-arm64 --self-contained
open src/DataBender.Desktop/bin/Release/net9.0/osx-arm64/publish/DataBender.app
```

(`osx-x64` pour un Mac Intel.) Une seule commande : `dotnet publish` assemble
aussi le `.app` automatiquement (cible MSBuild `BuildMacAppBundle`, voir la
section *App macOS* plus bas) — pas d'étape manuelle.

> **Premier lancement** : compilé sur place, le `.app` s'ouvre directement. Seule
> une copie téléchargée (une release GitHub) passe par Gatekeeper : l'app est
> signée ad hoc, mais pas notarisée (pas de compte Apple Developer). macOS affiche
> alors *« Élément « DataBender » non ouvert »* : *Terminé*, puis *Réglages
> Système → Confidentialité et sécurité → Ouvrir quand même*, une seule fois.
> Depuis macOS 15, clic droit → *Ouvrir* ne suffit plus.

## Tests

```bash
dotnet test                          # moteur, API
cd src/DataBender.Web && npm test    # logique du front
```

## Direction artistique

L'interface est construite avec **`@scrapnode/scrap-ui`**, la lib commune des
projets Scrap Node : jetons, thèmes clair et sombre, coquille d'application et
composants (curseurs, curseur double, listes, interrupteurs, zone de dépôt,
encadrés, barre d'état, panneau, onglet de document, règle temporelle,
transport). DataBender n'y ajoute que sa scène : les écrans de tracé et leurs
repères.

L'écran suit la direction « Studio » de la lib (inspirée d'Adobe Spectrum 2) :
l'onglet du fichier ouvert, avec une pastille cuivre dès qu'il diffère de
l'original ; dessous, **un seul cadre de tracé** — mini-carte, règle, original,
détruit, spectre, diff — dont toutes les voies partagent la colonne des tracés,
donc la même échelle, avec leurs étiquettes dans une colonne à gauche ; et le
transport, collé sous le cadre.

Deux règles tiennent l'écran :

- **le cuivre ne sert qu'à deux choses** — ce qui est actif, et ce qui est détruit.
  L'original est toujours gris. Une voie détruite entièrement cuivre veut dire qu'il
  ne reste rien d'intact.
- **l'encre est réservée à la lecture** — la tête de lecture ; la boucle est
  bleu-gris. Ni l'une ni l'autre ne désigne jamais une destruction.

Les canvas lisent les couleurs des jetons de données de la lib
(`--scrap-data-original`, `-altered`, `-diff-lo`/`-hi`, `-spectro-0` à `-2`) par
`ScrapTheme.color()`, et se redessinent quand le thème change.

L'app s'ouvre en thème clair, quel que soit le réglage du système. La bascule de
l'en-tête passe en sombre, et ce choix est mémorisé.

L'inspecteur est un `scrap-panel` : un titre, des sections repliables
(`details[scrap-disclosure]`) qui défilent d'un seul tenant, et un pied qui reste
en bas, toujours à portée — Annuler, Rétablir et Original en boutons-icônes,
Détruire à droite.

## Architecture

| Projet | Rôle |
|---|---|
| `src/DataBender.Core` | Moteur audio, sans aucune dépendance d'interface — testable seul |
| `src/DataBender.Server` | L'API (`/api`) et le service du front, partagés par les deux hôtes ; compile `DataBender.Web` dans son `wwwroot` |
| `src/DataBender.Web` | Le front, en Angular, sur `@scrapnode/scrap-ui` |
| `src/DataBender.WebHost` | Hôte web, ouvert dans un navigateur |
| `src/DataBender.Desktop` | Hôte natif : le même serveur, dans une fenêtre Photino au lieu d'un navigateur |
| `tests/DataBender.Core.Tests` | Tests du moteur |
| `tests/DataBender.Server.Tests` | Tests de l'API, sur un serveur en mémoire |

Le moteur partagé avec DataMosher, `DataGlitchCore`, arrive par le sous-module
du même nom.

### Le serveur et le front

Les octets ne quittent jamais .NET : le serveur garde, pour chaque fichier chargé,
l'original, l'état courant et le journal des passes. Il en garde trois au plus et
oublie ceux qui restent trente minutes sans requête. Le front ne reçoit que de quoi
dessiner et écouter :

| Requête | Rôle |
|---|---|
| `POST /api/files` | charge un WAV ; le corps est déjà coupé au cap, `X-File-Size` dit la taille réelle |
| `GET /api/files/{id}/view?start=&end=` | enveloppes original et détruit, diff et spectrogramme de la fenêtre visible |
| `POST /api/files/{id}/passes` | une passe de destruction ; renvoie l'historique, la boucle et la position de pré-roll |
| `POST /api/files/{id}/undo`, `redo`, `reset` | le journal |
| `GET /api/files/{id}/audio/original`, `current` | le WAV complet, pour l'écoute |
| `GET /api/files/{id}/export?format=` | l'export, écrit en flux : `repaired` (défaut, `…_databent.wav`) ou `raw` (`…_databent_brut.wav`) |
| `POST /api/files/{id}/export/save?format=` | app native : « Enregistrer sous », puis le serveur écrit le fichier |
| `GET /api/host` | `saveDialog` : l'hôte a-t-il un « Enregistrer sous » |

**L'export** est réparé par défaut : lisible partout, avec tout le glitch des
échantillons. Il reprend l'en-tête de l'original, recalcule les tailles `RIFF` et
`data` (fausses dans un fichier tronqué au cap), et en flottant remplace NaN et
infinis par 0 et borne à [-1, 1]. Avec l'en-tête protégé, en PCM entier et sans
troncature, il est identique au brut. Le brut, les octets tels quels, reste
proposé à côté du bouton Exporter. Dans un navigateur, l'export se télécharge
depuis son adresse ; dans l'app native, la WebView ne téléchargeant pas, le serveur
ouvre le dialogue « Enregistrer sous » de Photino et écrit lui-même le fichier,
tout ou rien (`ExportFile` de DataGlitchCore).

La zone ciblée, la bande et tous les réglages vivent dans le front et partent avec
chaque passe. Le zoom aussi se décide dans le front (`ViewWindow` y a son
équivalent exact) : seul le recalcul des rendus passe par le serveur.

### App macOS

`DataBender.Desktop` héberge Kestrel **dans le même process** que la fenêtre
native — pas un serveur à part qu'on irait ouvrir dans un navigateur. Au
démarrage : Kestrel écoute sur `127.0.0.1:0` (port libre choisi par l'OS),
[Photino.NET](https://github.com/tryphotino/photino.NET) ouvre une fenêtre
chargeant cette URL locale, et à la fermeture de la fenêtre Kestrel s'arrête
proprement. Aucune barre d'adresse, aucun onglet, jamais de Safari lancé — la
WKWebView n'est que le moteur de rendu interne de la fenêtre.

L'interface est une application web ordinaire, que la fenêtre charge comme le
ferait un navigateur : [Photino.NET](https://github.com/tryphotino/photino.NET)
"brut" ne fait qu'ouvrir une fenêtre sur une URL, sans pont natif à maintenir.

**Pourquoi `DataBender.Server` est une Razor Class Library** : ses fichiers
statiques — le front compilé — sont servis par les deux hôtes, à la racine du site
(`StaticWebAssetBasePath` vaut `/`). Depuis `bin/`, ces fichiers ne sont visibles
qu'à travers le manifeste des ressources statiques, que l'hôte ne charge de
lui-même qu'en environnement Development : `AddDataBender()` appelle donc
`UseStaticWebAssets()` explicitement, sans quoi la fenêtre native n'aurait pas de
front. Une fois publiés, les fichiers sont copiés dans le `wwwroot` de l'hôte.

Le front est produit pendant la compilation, après l'évaluation du projet, et ses
fichiers changent de nom avec leur contenu (`main-<hash>.js`). Le `wwwroot` n'est
donc déclaré qu'une fois `ng build` passé, avec les noms présents sur le disque :
déclaré à l'évaluation, il garderait les fichiers du build précédent, et la
définition des ressources statiques échouerait sur un fichier disparu.

**Assemblage du `.app`** — `dotnet publish` seul ne produit qu'un exécutable
nu ; macOS ne le reconnaît pas comme une application sans la structure
`Contents/{Info.plist,MacOS/,Resources/}`. La cible MSBuild `BuildMacAppBundle`
(`DataBender.Desktop.csproj`, déclenchée par `AfterTargets="Publish"` sur une
publication `osx-*` self-contained) appelle `bundle-mac-app.sh`. Le script
construit le bundle dans un dossier de travail placé dans le dossier de
publication, que le déplacement ignore, puis l'y installe en bloc : le
construire *directement* à sa place finale le ferait se déplacer dans lui-même.
Ce dossier de travail n'est pas dans `$TMPDIR` : depuis `~/Documents`
synchronisé par iCloud, macOS refuse d'y déplacer des dossiers (*« Resource
deadlock avoided »*), et l'app sortait sans `wwwroot/`. Un déplacement qui
échoue arrête désormais la publication. Le script est invoqué via
`sh script.sh` et non en exécution directe (`./script.sh`) : macOS a tué en
silence (`SIGKILL`) l'exécution directe d'un script tout juste créé, pendant le
développement de cette cible — passer par l'interpréteur, déjà "de confiance",
contourne le blocage.

L'icône du Dock et du Finder est `src/DataBender.Desktop/AppIcon.icns` : le logo
Scrap Node blanc sur une tuile cuivre. Le script la copie dans
`Contents/Resources/`, et `Info.plist` la désigne (`CFBundleIconFile`).

Le script **signe le `.app` ad hoc** (`codesign --sign -`), sans compte Apple
Developer ni notarisation. Le SDK ne signe que l'exécutable, comme un binaire
isolé : dans le bundle, cette signature réclame des ressources scellées
absentes, et une copie téléchargée était déclarée *« endommagée »* par
Gatekeeper, débloquable seulement au Terminal. Signée en entier, elle est
seulement *« non ouverte »*, et *Ouvrir quand même* la débloque (voir plus haut).
Retoucher le bundle après la publication, `Info.plist` compris, casse le sceau :
il faut le signer de nouveau (`codesign --force --deep --sign - DataBender.app`).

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

L'icône Windows est `src/DataBender.Desktop/AppIcon.ico` : la tuile cuivre avec
le logo Scrap Node blanc. Le `.exe` l'embarque (`ApplicationIcon`, y compris
depuis un build macOS), et `Program.cs` la pose sur la fenêtre pour la barre de
titre et la barre des tâches.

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
> niveau du paquetage (`.exe` présent, sous-système PE = GUI, icône intégrée,
> DLL natives `Photino.Native.dll` + `WebView2Loader.dll` incluses, assets
> identiques au build macOS). Il n'y a pas de machine Windows dans
> l'environnement de développement : la validation à l'exécution se fait côté
> utilisateur.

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
- **Zone** — deux poignées cuivre traversent les voies d'un seul tenant ; ce qui
  est hors zone est voilé. Elles se règlent aussi au clavier : flèches pour un
  centième de la vue, `maj` et flèches pour un dixième.
- **Diff octet** — fraction d'octets réellement modifiés par colonne. C'est une
  mesure exacte, pas une comparaison d'enveloppes (qui sature vite et sous-estime
  les gros changements).
- **Lecture** — le transport, sous le cadre : retour au début, lecture, boucle,
  minutage, et le choix de la piste écoutée (Original ou Détruit). Une seule joue
  à la fois : on compare, on ne superpose pas.
- **Tête de lecture** — partagée par les deux courbes, pour que l'A/B reparte
  toujours du même endroit. Un clic sur une courbe (ailleurs que sur les
  poignées) la repositionne.
- **Pré-roll** — après chaque destruction, la tête se replace automatiquement le
  délai choisi *avant le premier octet réellement détruit*, pour entendre la
  transition propre → glitch. Jamais avant le début du fichier : si la destruction
  commence plus tôt que le pré-roll, on démarre à 0.
- **Spectrogramme** du signal détruit, en échelle log. C'est là qu'on voit la bande
  réellement touchée, et donc là que les repères horizontaux ont un sens.
- **Repères de bande** (case à cocher) — deux barres horizontales sur le
  spectrogramme, aux limites de la bande visée ; le spectre hors bande est voilé.
- **Boucle** (bouton du transport) — rejoue en continu du pré-roll jusqu'à la fin de la
  destruction, matérialisée par la zone bleue en pointillés. La boucle est élargie
  si la destruction est trop courte pour être entendue, et bornée à la fin du
  fichier. Elle est surveillée à la fois par `requestAnimationFrame` et par
  `timeupdate` : le premier est suspendu quand l'onglet passe en arrière-plan,
  le second continue d'arriver.

Si le header a été détruit (protection décochée), le navigateur ne peut plus
décoder l'audio : l'app le dit explicitement au lieu de rester muette.

### Zoom temporel

La molette zoome **autour du point sous le curseur**, qui ne bouge pas pendant
l'opération. `maj`+molette fait défiler, la mini-carte en haut du cadre situe la
fenêtre dans le fichier et se glisse pour naviguer, la règle gradue la fenêtre
visible, et quatre boutons, à droite du transport, couvrent le reste : `–`, `+`,
`Zone` (cadrer sur la sélection) et `Tout`.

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
| `flèches` sur une poignée | déplace la borne de la zone (`maj` : dix fois plus) |

Le clic droit garde la position et l'état de lecture : basculer en pleine lecture
enchaîne sur l'autre version au même endroit du signal — c'est ce qui rend la
différence audible immédiatement. La piste active est signalée par son étiquette
en encre forte et par le choix du transport ; l'autre est estompée.

L'espace n'est pas capté quand le focus est dans un champ de saisie (seed), une
liste ou l'entête d'une section repliable, pour ne pas gêner la frappe.

Pour que le basculement soit instantané, la piste détruite est préchargée après
chaque passe — mais seulement sous 64 Mo. Au-delà, elle est récupérée à la demande
au premier basculement, plutôt que de transférer des dizaines de Mo à chaque passe.

## Pièges connus

- **Envoi coupé au cap** — le navigateur n'envoie que les octets que le serveur
  gardera, et la taille réelle dans `X-File-Size` : un envoi que le serveur
  cesserait de lire en route casserait la connexion. La route d'envoi lève aussi la
  limite de 30 Mo que Kestrel impose par défaut aux requêtes.
- **Cap RAM** — les offsets sont des `int`. Le cap doit rester < 2 Go. Pour aller
  au-delà (vidéo), il faudra passer en memory-map / fenêtre glissante.

## État

Fait : moteur + journal undo/redo, destruction orientée en temps **et en fréquence**,
zone à la souris et au clavier, waveform, spectrogramme, diff octet, lecture des
deux versions avec tête partagée, pré-roll, boucle sur la zone détruite, A/B au
clavier et à la souris, export, front Angular sur la lib commune, **app native
macOS et Windows** (même serveur, sans navigateur).

Pas encore fait : repères de bande déplaçables directement sur le spectrogramme
(aujourd'hui ils suivent le curseur double), et opérateurs travaillant directement
dans le domaine fréquentiel.

## Licence

Apache 2.0, voir `LICENSE` et `NOTICE`. La licence porte sur le code : elle ne
cède ni le nom « Scrap », ni les logos, ni les autres signes distinctifs des
projets Scrap Node.

L'app native embarque des composants tiers, chacun sous sa licence : le runtime
.NET, Photino, le chargeur WebView2 sous Windows et les paquets du front.
[`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) les recense. La publication le
copie à côté de l'exécutable, avec `LICENSE`, `NOTICE` et les licences du runtime.
