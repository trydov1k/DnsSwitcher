#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "$0")/.." && pwd)
version=${1:-0.5.0~dev}
artifacts="$root/artifacts"
server="$artifacts/linux-server"
desktop="$artifacts/linux-desktop"
stage="$artifacts/linux-deb"
installed="$stage/opt/dnsswitcher"

dotnet publish "$root/src/DnsSwitcher.Cli" -c Release -r linux-x64 --self-contained true -m:1 -o "$server"
dotnet publish "$root/src/DnsSwitcher.LinuxDesktop" -c Release -r linux-x64 --self-contained true -m:1 -o "$desktop"

install -d "$installed" "$stage/DEBIAN" "$stage/usr/share/applications" \
    "$stage/usr/share/icons/hicolor/scalable/apps" "$stage/usr/share/doc/dnsswitcher"
cp -a "$desktop/." "$installed/"
install -m 755 "$server/dnsswitcher" "$installed/dnsswitcher"
install -m 644 "$server/dnsswitcher.dll" "$server/dnsswitcher.deps.json" \
    "$server/dnsswitcher.runtimeconfig.json" "$installed/"
install -m 644 "$root/LICENSE" "$stage/usr/share/doc/dnsswitcher/copyright"
install -m 644 "$root/src/DnsSwitcher.App/Assets/dns-on.svg" \
    "$stage/usr/share/icons/hicolor/scalable/apps/dnsswitcher.svg"
install -m 644 "$root/LICENSE" "$server/LICENSE"
cat > "$stage/DEBIAN/control" <<CONTROL
Package: dnsswitcher
Version: $version
Architecture: amd64
Maintainer: DnsSwitcher contributors
Depends: libc6, libgcc-s1, libstdc++6, libssl3 | libssl3t64, libicu72 | libicu74 | libicu76 | libicu77 | libicu78, libx11-6, libice6, libsm6, libfontconfig1, libgl1, libxcb1, libxkbcommon0, pkexec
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
dpkg-deb --root-owner-group --build "$stage" "$artifacts/DnsSwitcher-Linux-Desktop-x64.deb"
tar -czf "$artifacts/DnsSwitcher-Linux-Server-x64.tar.gz" -C "$server" .
