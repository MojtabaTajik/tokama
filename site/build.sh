#!/usr/bin/env bash
# Builds the project page into a new folder. Nothing is downloaded, and nothing in the repo changes.
#
#   bash site/build.sh <out>
#
# Colours, the paper, fonts, buttons and the mascot are taken from the app's own files
# at each build, so the page has no copy of them that can get old.
set -euo pipefail
out=${1:?the folder to make}
[[ $out == /* ]] || out=$PWD/$out
cd "$(dirname "$0")/.."
[ ! -e "$out" ] || { echo "::error::$out is there already" >&2; exit 1; }

styles=src/Tokama/Styles/Shared assets=src/Tokama/wwwroot/shared
mkdir -p "$out/privacy" "$out/img" "$out/fonts" "$out/paper"
{
  cat "$styles/Tokens/tokens.css"
  paper='s#/_content/Tokama/shared/paper/#paper/#'
  sed "$paper" "$styles/Tokens/Themes/dark.css"
  # The app's "system" theme: dark, and light when the device asks for it.
  echo "@media (prefers-color-scheme: light) {"
  sed -e 's/:root\[data-theme="light"\]/:root/' -e "$paper" "$styles/Tokens/Themes/light.css"
  echo "}"
  sed 's#/_content/Tokama/shared/fonts/#fonts/#' "$styles/Base/fonts.css"
  cat "$styles/Base/reset.css" "$styles/Base/elements.css"
  for part in Button/button Icon/icon Logo/logo Mascot/mascot Shell/shell; do cat "$styles/Components/$part.css"; done
  cat site/site.css
} > "$out/site.css"

cp site/index.html "$out/"
cp site/privacy/index.html "$out/privacy/"
cp site/img/*.webp site/img/share.png "$out/img/"
cp "$assets"/fonts/*.woff2 "$out/fonts/"
cp "$assets"/paper/*.webp "$out/paper/"
cp "$assets"/licenses/OFL-*.txt "$out/fonts/"
cp "$assets/mascot.svg" "$assets/favicon.svg" "$out/"
echo "Built the project page in $out"
