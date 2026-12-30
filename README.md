# DnsSwitcher

**English** · [Русский](README.ru.md) · [Releases](https://github.com/trydov1k/DnsSwitcher/releases) · [MIT](LICENSE)

DnsSwitcher compares IPv4 DNS servers by response time, reliability and access to the sites you choose. Apply the best result or pick a server for a specific network interface on Windows or Linux.

## Downloads

| Platform | Download for x64 | Interface |
| --- | --- | --- |
| Windows 11 Desktop | [DnsSwitcher-Setup-x64.exe](https://github.com/trydov1k/DnsSwitcher/releases/latest/download/DnsSwitcher-Setup-x64.exe) | Window and system tray |
| Windows 11 Server | [DnsSwitcher-Server-Setup-x64.exe](https://github.com/trydov1k/DnsSwitcher/releases/latest/download/DnsSwitcher-Server-Setup-x64.exe) | CLI and Windows service |
| Linux Desktop (Debian/Ubuntu) | [DnsSwitcher-Linux-Desktop-x64.deb](https://github.com/trydov1k/DnsSwitcher/releases/latest/download/DnsSwitcher-Linux-Desktop-x64.deb) | GUI on X11 or XWayland |
| Linux Server | [DnsSwitcher-Linux-Server-x64.tar.gz](https://github.com/trydov1k/DnsSwitcher/releases/latest/download/DnsSwitcher-Linux-Server-x64.tar.gz) | CLI |

**Before switching**, record any manually configured DNS addresses. On Windows, disconnecting enables automatic IPv4 DNS. On Linux, it restores the previous DNS list.

For a first check without changing system DNS, use the [CLI](#command-line) command `test` without `--warp`.

## Desktop setup

**Windows 11.** Run the Desktop installer and approve the DnsSwitcher service. It applies DNS settings on behalf of the app. No separate .NET installation is needed. The Desktop and Server editions share the same service and installation directory. Save your custom configuration and uninstall the current edition before switching.

**Debian or Ubuntu.** From the download directory, run

```sh
sudo apt install ./DnsSwitcher-Linux-Desktop-x64.deb
```

Open DnsSwitcher from the applications menu. Linux requires an active `systemd-resolved` instance handling system name resolution. The desktop app uses PolicyKit to request permission for DNS changes.

### Compare and switch

1. Open **Настройки** (Settings), select your active network interface and save it. Review the DNS servers and sites to test.
2. Open **Проверка DNS** (DNS check). Clear **Проверить с WARP** to test without a tunnel, then select **Проверить DNS**.
3. Compare site availability and response times. Select **Подключить** (Connect) beside a result to apply it without another benchmark.
4. Use **Отключить** (Disconnect) when finished. On Windows, this option is in the tray menu.

Windows tests DNS over HTTPS (DoH) when a server has an HTTPS endpoint. If a domain fails to resolve to IPv4 over DoH, the app retries that server using plain DNS. Linux applies plain IPv4 DNS and preserves IPv6 servers. Linux interface changes can be lost when an interface is recreated or the network service restarts.

### Optional integrations

Cloudflare WARP and Zapret are separate components. A manual WARP test temporarily applies each candidate’s DNS settings, restores the original DNS list and leaves WARP disconnected. Check the automatic WARP connection setting before applying a result.

The Windows Zapret configuration test stops active connections and switches the adapter to automatic DNS. See the [detailed Russian guide](README.ru.md#zapret) for setup and side effects.

## Command line

Windows installs the CLI with the application. In PowerShell, run

```powershell
& "$env:ProgramFiles\DnsSwitcher\dnsswitcher.exe" --help
```

On Linux Server, extract the archive to a dedicated directory and open it in a terminal. No separate .NET installation is required. Replace `eth0` with the interface name returned by the first command.

```sh
./dnsswitcher interfaces
./dnsswitcher status --interface eth0
./dnsswitcher test --interface eth0
```

Run the following commands individually as needed.

| Linux command | Effect |
| --- | --- |
| `sudo ./dnsswitcher connect --interface eth0` | Test and apply the best server |
| `sudo ./dnsswitcher connect --interface eth0 --dns 1.1.1.1` | Apply an enabled address from the configuration |
| `sudo ./dnsswitcher disconnect --interface eth0` | Restore the previous DNS list |

On Linux, `connect`, `disconnect` and `test --warp` require root. On Windows, add `--plain` to a test or connection to use plain DNS.

### Configuration

Edit servers and test sites in Settings. The release defaults are [dns.config](defaults/dns.config) and [servicesToUnblock.config](defaults/servicesToUnblock.config). Linux reads user settings from `$XDG_CONFIG_HOME/dnsswitcher` or `~/.config/dnsswitcher`. When running through `sudo`, use `--config-dir` with an absolute directory path to select your own files for a test or connection.

Exit codes are `0` for success, `1` for failure, `2` for invalid arguments, `3` for no suitable DNS server and `130` for cancellation.

## Updates

Desktop checks for stable releases at startup and asks before installing. It verifies the package size and SHA-256 digest. For Server, run `dnsswitcher update` (or `./dnsswitcher update` from the extracted Linux directory). Linux Server keeps the old directory alongside the new version and needs write access to the parent directory.

## Build and test

Use the .NET 10 SDK. Run the tests from the repository root.

```sh
dotnet run --project tests/DnsSwitcher.Tests -c Release
```

For Windows installers, use PowerShell 7 and Inno Setup 6 with [Build.ps1](installer/Build.ps1). For Linux packages, see [BuildLinux.sh](installer/BuildLinux.sh).

[Design notes](ANALYTICS.md) and [architecture](ARCHITECTURE.md) are in Russian.

## License

DnsSwitcher is licensed under the [MIT License](LICENSE). Optional components retain their own [licenses and terms](README.ru.md#лицензии).
