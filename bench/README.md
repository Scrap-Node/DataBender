# Banc de mesure

Le banc de la refonte du buffer de DataGlitchCore
([spec](https://github.com/Scrap-Node/documentation/blob/docs/dataglitchcore-buffer/specs/dataglitchcore-buffer.md),
§13.3), côté DataBender. Il tourne hors CI, sur la machine de référence (D15) : il
demande des WAV de plusieurs centaines de Mo et plusieurs Go de mémoire. La CI ne
fait que le compiler, pour qu'il suive l'API.

```bash
dotnet run -c Release -p:SkipWebBuild=true --project bench/DataBender.Bench -- --label base
```

À lancer depuis la racine du dépôt : le compte rendu note les commits de DataBender et
du sous-module. Il s'écrit dans `bench/mesures/<date>-<label>.md`, avec sa version
JSON, et sur la sortie standard.

## Ce qu'il mesure

Tout passe par l'API, sur un serveur de test en mémoire : chaque mesure est celle d'une
vraie requête, avec ce que l'API calcule autour (le pourcentage modifié après une
passe ou une annulation, par exemple). Pour chaque WAV (256 Mio et 1 Gio, 48 kHz,
stéréo, 16 bits), dans un processus neuf :

- le chargement, envoyé comme le fait le front ;
- des passes par défaut de l'inspecteur (Xor, densité 15 %, blocs de 64 o, tout le
  signal, toute la bande) ;
- après 1, 10 et 20 passes :
  - la mémoire : le tas managé après une collecte complète, et l'empreinte du
    processus (`phys_footprint`, ce qu'affiche le Moniteur d'activité) ;
  - une vue zoomée (1 % du signal) et la vue dézoomée (tout le signal), médiane de
    trois ;
  - l'export par « Enregistrer sous », WAV réparé ;
  - annuler et rétablir ;
- le retour à l'original, en fin de série.

Les WAV sont fabriqués par le banc (sinus et bruit) et gardés dans `--data` (par
défaut `$TMPDIR/dgc-bench`).

## Garde-fou

Avant la refonte, chaque passe coûte environ la moitié de la taille du fichier en
mémoire. Le banc s'arrête avant de dépasser `--max-gb` d'empreinte (9 Go par défaut),
et le dit dans le compte rendu. La fusion n'existe qu'à partir du lot 3.
