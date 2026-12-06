# GlintBox

[简体中文](README.md) | **English**

A Windows 11 desktop `sing-box` proxy client built with **.NET 9 + WPF-UI**, providing subscription and node management, routing rules, DNS override, WFP kill switch protection, and GitHub Release auto-update.

## Key Features

- **Node & Subscription Management**
  - Supports importing standard node URIs, Base64 subscriptions, Clash YAML, and sing-box JSON configurations.
  - Supports renaming imported subscriptions anytime, batch latency testing, real region detection, sequential speed testing, favorite starring, and per-node parameter editing.
- **Routing & Presets**
  - Supports switching between `Rule / Global / Direct` routing modes, built-in Claude/AI routing presets, local `.srs` rule-set updates, and rule-hit simulation.
- **Connection Guard & Leak Protection**
  - Supports System Proxy and TUN virtual network adapter modes, custom DNS override, automatic reconnect watchdog, and Windows Filtering Platform (WFP) Kill Switch protection (stays active even after manual disconnect or before VPN connection).
- **Live Monitoring & Quick Controls**
  - Supports real-time traffic speed monitoring, active connection inspection, redacted log export, encrypted configuration backup/restore, desktop floating speed overlay, and system tray quick controls.
- **Overwrite Install & Auto-Update**
  - The Windows installer automatically detects existing installations and preserves user configurations (subscriptions, nodes, and settings) during overwrite installation.
  - Checks GitHub Releases once per session after the first verified proxy connection, displays an `Update` pill in the main title bar only when a newer version is available, and supports one-click download, SHA-256 verification, silent overwrite installation, and automatic restart.

## Building from Source

### Requirements

- Windows 10 / 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- (Optional, for installer packaging only) [Inno Setup 6](https://jrsoftware.org/isinfo.php)

### Prepare the sing-box Core

Large binary core executables are excluded from Git tracking. Before building or packaging locally, download the Windows amd64 binary (currently targeting `v1.14.8`) from [SagerNet/sing-box Releases](https://github.com/SagerNet/sing-box/releases) and place `sing-box.exe` at:

```text
assets/core/sing-box.exe
```

### Build & Test

```powershell
dotnet build GlintBox.sln -c Release
dotnet test GlintBox.sln -c Release --no-build
```

### Package Windows Installer

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.0.0
```

Build outputs are generated in `installer\output\`:
- `GlintBox-Setup-1.0.0-win-x64.exe`
- `SHA256SUMS.txt`

## Release Automation Workflow

The repository includes `.github/workflows/release.yml`: pushing a `v*` tag (for example `git tag -a v1.0.0 -m "Release notes" && git push origin v1.0.0`) or triggering the workflow manually via GitHub Actions automatically downloads the `sing-box` Windows amd64 core, runs tests, builds the installer and `SHA256SUMS.txt`, and publishes them to the GitHub Release. When using an annotated tag (`git tag -a`), the tag message is used directly as the Release notes.

## License & Acknowledgments

- Licensed under the [MIT License](LICENSE).
- Powered by [SagerNet/sing-box](https://github.com/SagerNet/sing-box) as the core proxy engine.
- Built with [WPF-UI](https://github.com/lepoco/wpfui) for the desktop UI framework.
