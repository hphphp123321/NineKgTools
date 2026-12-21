#!/usr/bin/env bash
# Local qualification only, never download release history or upload packages.
set -euo pipefail
cd "$(dirname "$0")/../.."
rid=${1:?missing runtime identifier}
version=$(dotnet msbuild NineKgTools.Desktop -getProperty:Version | tr -d '\r')
assets=NineKgTools.Desktop/Assets
opts=()
case "$rid" in
  win-x64)
    channel=win
    exe=NineKgTools.Desktop.exe
    opts=(-i "$assets/app.ico" --msi --instLocation Either
          --instWelcome "$assets/msi-welcome.txt" --instConclusion "$assets/msi-conclusion.txt"
          --msiBanner "$assets/msi-banner.bmp" --msiLogo "$assets/msi-logo.bmp")
    ;;
  osx-x64|osx-arm64)
    channel=osx
    if [[ $rid == osx-arm64 ]]; then channel=osx-arm64; fi
    exe=NineKgTools.Desktop
    mkdir -p publish/icon.iconset
    for size in 16 32 128 256 512; do
      sips -z "$size" "$size" "$assets/app-icon.png" --out "publish/icon.iconset/icon_${size}x${size}.png"
      sips -z "$((size*2))" "$((size*2))" "$assets/app-icon.png" --out "publish/icon.iconset/icon_${size}x${size}@2x.png"
    done
    iconutil -c icns publish/icon.iconset -o publish/app.icns
    opts=(-i publish/app.icns)
    ;;
  *) echo "Unsupported RID $rid" >&2; exit 1 ;;
esac
vpk pack -u NineKgToolsDesktop -v "$version" -p publish/native -e "$exe" --channel "$channel" \
  --packTitle "NineKgTools Desktop" --packAuthors hphphp123321 "${opts[@]}"
ls -lh Releases
python - "$rid" <<'PY'
import sys, zipfile
from pathlib import Path
root = Path("Releases")
bundle, = root.glob("*-full.nupkg")
with zipfile.ZipFile(bundle) as package:
    assert package.testzip() is None
    assert any(name.endswith("NineKgTools.Core.dll") for name in package.namelist())
for suffix in ((".msi", ".exe") if sys.argv[1] == "win-x64" else (".pkg",)):
    assert any(p.stat().st_size > 0 for p in root.glob("*" + suffix)), suffix
PY
