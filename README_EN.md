# GlintBox

[简体中文](README.md) | **English**

Cross-platform proxy client repository powered by **sing-box (`v1.14.8`)**, containing both the **Windows 11 Desktop Client (.NET 9 + WPF-UI)** and the **Android Client (Kotlin + Jetpack Compose + Material You + `libbox.aar`)**, with full `.glintbox.json` encrypted backup compatibility and unified multi-platform GitHub Releases.

## Repository Layout

```text
GlintBox/
├── windows/        # Windows 11 desktop client (GlintBox.sln, src/, tests/, installer/)
├── android/        # Android client (Gradle + Kotlin + Jetpack Compose + libbox.aar)
├── shared/         # Shared assets (rulesets/*.srs and app icons)
└── .github/        # Unified multi-platform Release build & publish workflow
```

## Key Features

### Windows Desktop (`windows/`)
- **Node & Subscription Management**: URI links, Base64, Clash YAML, and sing-box JSON import, subscription renaming, batch latency testing, region detection, sequential speed testing, and per-node editing.
- **Routing & Leak Protection**: `Rule / Global / Direct` modes, Claude/AI presets, local `.srs` rule-sets, DNS override, System Proxy and TUN modes, automatic reconnect watchdog, and WFP Kill Switch.
- **Overwrite Install & Auto-Update**: Preserves configs across upgrades and supports one-click GitHub Release verification and silent updates.

### Android Client (`android/`)
- **Native Material You UI**: Kotlin + Jetpack Compose Material 3 with Android 12+ dynamic wallpaper theming and Light/Dark/System modes across 4 tabs (Dashboard / Nodes / Routing / Settings).
- **Isolated `:bg` Process + `libbox`**: Runs official `libbox.aar` (`sing-box v1.14.8`) inside a dedicated `:bg` `VpnService` process with live notification speed, Quick Settings Tile, boot auto-start, Doze pause/wake, and automatic reconnect on Wi-Fi/5G transitions.
- **Per-App Proxy & Full Routing**: Supports All / Include (whitelist) / Exclude (blacklist) per-app proxy, custom rules, rule-hit simulation, `.srs` rule-set updates, DNS override, and FakeIP/RealIP modes.
- **QR Scan & Cross-Platform Sync**: CameraX + ZXing offline QR scanner & gallery decoder, node QR sharing, and byte-compatible `.glintbox.json` plain & PBKDF2-SHA256 + AES-256-GCM encrypted backup import/export with Windows.
- **In-App Updater**: Selects the matching CPU ABI `.apk` from GitHub Releases, verifies SHA-256, and launches the package installer.

## Download & Install

Grab the latest release from [GitHub Releases](https://github.com/lonleo2801/GlintBox/releases/latest):
- **Windows (x64)**: `GlintBox-Setup-*-win-x64.exe`
- **Android**: `GlintBox-*-android-arm64-v8a.apk`, `armeabi-v7a.apk`, `x86_64.apk`, or `GlintBox-*-android-universal.apk`

## Building from Source

### 1. Windows Client
- Requirements: Windows 10/11 (x64), [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0), optional [Inno Setup 6](https://jrsoftware.org/isinfo.php).
- Place `sing-box.exe` (`v1.14.8` windows-amd64) at `windows/assets/core/sing-box.exe`:
```powershell
dotnet build windows\GlintBox.sln -c Release
dotnet test windows\GlintBox.sln -c Release --no-build
powershell -ExecutionPolicy Bypass -File windows\installer\build-installer.ps1 -Version 1.1.0
```

### 2. Android Client
- Requirements: OpenJDK 17, Android SDK (API 35) & NDK r28, and Go 1.26.11 (if compiling `libbox.aar` locally).
- Place compiled `libbox.aar` at `android/app/libs/libbox.aar` and configure `sdk.dir` (and optional `signing.*`) in `android/local.properties`:
```powershell
cd android
.\gradlew.bat testDebugUnitTest
.\gradlew.bat assembleRelease
```

### 3. GitHub Actions Release Signing Secrets (Recommended)
To produce signed Android Release APKs in GitHub Actions that support seamless in-app upgrades, configure:
- `ANDROID_KEYSTORE_BASE64`: Base64-encoded `.jks` keystore file
- `ANDROID_KEYSTORE_PASSWORD`: Keystore password
- `ANDROID_KEY_ALIAS`: Key alias
- `ANDROID_KEY_PASSWORD`: Key password

## License & Acknowledgments

- Licensed under the [MIT License](LICENSE).
- Core proxy engine powered by [SagerNet/sing-box](https://github.com/SagerNet/sing-box).
- Windows desktop UI powered by [WPF-UI](https://github.com/lepoco/wpfui).
- Android UI built with Jetpack Compose & Material 3.
