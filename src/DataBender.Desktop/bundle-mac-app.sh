#!/bin/sh
# Assemble le .app depuis la sortie de "dotnet publish", appelé automatiquement
# par une cible MSBuild après publication (voir DataBender.Desktop.csproj).
# "dotnet publish" seul ne produit qu'un exécutable nu : sans ce script, macOS
# ne reconnaît pas DataBender comme une application (pas de LaunchServices, pas
# d'icône, la fenêtre native n'apparaît même pas dans le sélecteur d'apps).
set -eu

PUBLISH_DIR=$1   # ex: bin/Release/net9.0/osx-arm64/publish/
PLIST_SRC=$2     # ex: src/DataBender.Desktop/Info.plist
ICON_SRC=$3      # ex: src/DataBender.Desktop/AppIcon.icns

PUBLISH_DIR=${PUBLISH_DIR%/}
APP_NAME="DataBender.app"

# Le bundle est construit dans un dossier de travail, puis déplacé en bloc à
# la fin. Ce dossier vit DANS PUBLISH_DIR, donc sur le même volume, et "find"
# l'ignore. Il ne vit plus dans $TMPDIR : depuis un dossier synchronisé par
# iCloud (~/Documents), macOS refuse de déplacer un dossier vers /var/folders
# (« Resource deadlock avoided »). Les fichiers passaient, pas wwwroot/ :
# l'app s'ouvrait sur une fenêtre vide.
WORK_DIR=$(mktemp -d "$PUBLISH_DIR/.bundle.XXXXXX")
WORK_NAME=$(basename "$WORK_DIR")
trap 'rm -rf "$WORK_DIR"' EXIT
TMP_APP="$WORK_DIR/$APP_NAME"
mkdir -p "$TMP_APP/Contents/MacOS" "$TMP_APP/Contents/Resources"

# Le bundle d'une publication précédente doit partir AVANT le find : "dotnet
# publish" ne vide pas le dossier, et le find l'emportait sinon dans
# Contents/MacOS du nouveau — un .app imbriqué de plus à chaque publication.
rm -rf "${PUBLISH_DIR:?}/$APP_NAME"

# Déplacé par lots ("{} +") : si un "mv" échoue, "find" échoue aussi, et
# "set -e" arrête la publication. Avec "\;", l'échec passait inaperçu et la
# publication annonçait une app incomplète.
find "$PUBLISH_DIR" -mindepth 1 -maxdepth 1 ! -name "$WORK_NAME" \
  -exec sh -c 'mv "$@" "$0"' "$TMP_APP/Contents/MacOS/" {} +

cp "$PLIST_SRC" "$TMP_APP/Contents/Info.plist"
# L'icône du Dock et du Finder : Info.plist la désigne (CFBundleIconFile),
# macOS la cherche dans Contents/Resources.
cp "$ICON_SRC" "$TMP_APP/Contents/Resources/AppIcon.icns"

mv "$TMP_APP" "$PUBLISH_DIR/$APP_NAME"

# lève le quarantine flag laissé par des builds précédents ; sans intérêt
# (et donc sans gravité) si aucun n'était présent
xattr -cr "$PUBLISH_DIR/$APP_NAME" 2>/dev/null || true

# Signature ad hoc du bundle entier. Le SDK ne signe que l'exécutable, comme un
# binaire isolé : une fois dans le bundle, sa signature réclame des ressources
# scellées qui n'existent pas (« code has no resources but signature indicates
# they must be present »). Une fois téléchargée, l'app était alors « endommagée »
# pour Gatekeeper, et seul le Terminal la débloquait. Signé ad hoc, le bundle est
# cohérent : macOS le dit seulement non vérifié, et « Ouvrir quand même » (Réglages
# Système → Confidentialité et sécurité) le débloque. Retoucher le bundle après
# coup, Info.plist compris, casse le sceau : il faut alors le signer de nouveau.
if command -v codesign >/dev/null 2>&1; then
  codesign --force --deep --sign - "$PUBLISH_DIR/$APP_NAME"
  codesign --verify --deep --strict "$PUBLISH_DIR/$APP_NAME"
else
  echo "Attention : codesign introuvable, le .app n'est pas signé. Téléchargé, macOS le dira endommagé." >&2
fi

echo "App assemblée : $PUBLISH_DIR/$APP_NAME"
