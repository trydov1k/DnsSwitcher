#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "$0")/.." && pwd)
version=${1:-0.6.2~dev}
assembly_version=${version/\~/-}
artifacts="$root/artifacts"
mkdir -p "$artifacts"
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
server="$scratch/server"
desktop="$scratch/desktop"
stage="$scratch/deb"
installed="$stage/opt/dnsswitcher"

dotnet publish "$root/src/DnsSwitcher.Cli" -c Release -r linux-x64 --self-contained true -p:Version="$assembly_version" -m:1 -o "$server"
dotnet publish "$root/src/DnsSwitcher.LinuxDesktop" -c Release -r linux-x64 --self-contained true -p:Version="$assembly_version" -m:1 -o "$desktop"

install -d "$installed" "$stage/DEBIAN" "$stage/usr/share/applications" \
    "$stage/usr/share/icons/hicolor/scalable/apps" "$stage/usr/share/doc/dnsswitcher"
cp -a "$desktop/." "$installed/"
install -m 755 "$server/dnsswitcher" "$installed/dnsswitcher"
install -m 644 "$server/dnsswitcher.dll" "$server/dnsswitcher.deps.json" \
    "$server/dnsswitcher.runtimeconfig.json" "$installed/"
install -m 644 "$root/LICENSE" "$stage/usr/share/doc/dnsswitcher/copyright"
notices="$stage/usr/share/doc/dnsswitcher/licenses"
install -d "$notices" "$server/licenses"
install -m 644 "$root"/installer/licenses/*.txt "$notices/"
python3 - "$root/src/DnsSwitcher.LinuxDesktop/obj/project.assets.json" \
    "$desktop/dnsswitcher-desktop.deps.json" "$notices" "$server/licenses" <<'PY'
import json
import shutil
import sys
from pathlib import Path

assets, dependencies, desktop_notices, server_notices = map(Path, sys.argv[1:])
roots = json.loads(assets.read_text())["packageFolders"]
packages = json.loads(dependencies.read_text())["libraries"]
for key in packages:
    name, version = key.split("/", 1)
    if name.startswith("runtimepack.Microsoft.NETCore.App.Runtime."):
        package = name.removeprefix("runtimepack.").lower()
        targets = (desktop_notices, server_notices)
    elif name in {"HarfBuzzSharp", "HarfBuzzSharp.NativeAssets.Linux", "SkiaSharp", "SkiaSharp.NativeAssets.Linux"}:
        package = name.lower()
        targets = (desktop_notices,)
    else:
        continue
    source = next(Path(root, package, version) for root in roots if Path(root, package, version).is_dir())
    for file in source.iterdir():
        if file.name.upper() in {"LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"}:
            for target in targets:
                shutil.copyfile(file, target / f"{package}-{file.name.lower()}")
PY
install -m 644 "$root/src/DnsSwitcher.App/Assets/dns-on.svg" \
    "$stage/usr/share/icons/hicolor/scalable/apps/dnsswitcher.svg"
install -m 644 "$root/LICENSE" "$server/LICENSE"
cat > "$stage/DEBIAN/control" <<CONTROL
Package: dnsswitcher
Version: $version
Architecture: amd64
Maintainer: DnsSwitcher contributors
Depends: libc6, libgcc-s1, libstdc++6, libssl3 | libssl3t64, libicu72 | libicu74 | libicu76 | libicu77 | libicu78, libx11-6, libice6, libsm6, libfontconfig1, libgl1, libxcb1, libxkbcommon0, pkexec
Recommends: x-terminal-emulator
Section: net
Priority: optional
Description: DnsSwitcher desktop application
 Tests and changes DNS settings and controls installed WARP and Zapret clients.
CONTROL
cat > "$stage/usr/share/applications/dnsswitcher.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=DnsSwitcher
Exec=/opt/dnsswitcher/dnsswitcher-desktop
Icon=dnsswitcher
Terminal=false
Categories=Network;
DESKTOP
dpkg-deb --root-owner-group --build "$stage" "$scratch/DnsSwitcher-Linux-Desktop-x64.deb"
(cd "$server" && printf '%s\n' * .dnsswitcher-server) > "$server/.dnsswitcher-server"
tar -czf "$scratch/DnsSwitcher-Linux-Server-x64.tar.gz" -C "$server" .
mv "$scratch"/DnsSwitcher-Linux-* "$artifacts/"
