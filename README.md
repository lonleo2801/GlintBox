# GlintBox

**简体中文** | [English](README_EN.md)

基于 **sing-box (`v1.14.8`)** 的跨平台代理客户端仓库，包含 **Windows 11 桌面端（.NET 9 + WPF-UI）** 与 **Android 客户端（Kotlin + Jetpack Compose + Material You + `libbox.aar`）**，支持多端 `.glintbox.json` 加密配置无损互通与同一 GitHub Release 多平台统一发版。

## 仓库目录结构

```text
GlintBox/
├── windows/        # Windows 11 桌面端 (GlintBox.sln, src/, tests/, installer/)
├── android/        # Android 客户端 (Gradle + Kotlin + Jetpack Compose + libbox.aar)
├── shared/         # 跨端共享资源 (rulesets/*.srs 与品牌图标)
└── .github/        # 统一多平台 Release 构建与发布流水线
```

## 主要特性

### Windows 桌面端 (`windows/`)
- **节点与订阅管理**：支持节点 URI、Base64 订阅、Clash YAML 与 sing-box JSON 导入，支持订阅重命名、批量测延迟、地区识别、串行测速与参数编辑。
- **分流与防泄漏**：支持 `规则 / 全局 / 直连` 模式、内置 Claude/AI 预设、本地 `.srs` 规则集更新、DNS 覆写、系统代理与 TUN 虚拟网卡、断线自动重连及基于 WFP 的断网保护。
- **覆盖安装与自动更新**：覆盖安装自动保留已有配置，支持检查 GitHub Release 一键下载校验并静默升级。

### Android 客户端 (`android/`)
- **原生 Material You 界面**：Kotlin + Jetpack Compose Material 3，支持 Android 12+ 动态壁纸取色与浅色/深色/跟随系统主题，底部 4 标签页导航（仪表盘 / 节点 / 分流 / 设置）。
- **独立 `:bg` 进程与 `libbox` 内核**：独立后台 `VpnService` 进程运行官方 `libbox.aar`（`sing-box v1.14.8`），支持通知栏实时网速、快捷控制磁贴 (QS Tile)、开机自启、息屏/Doze 节电与 Wi-Fi/5G 切换自动重连守护。
- **分应用代理与完整分流**：支持全部代理 / 白名单 / 黑名单分应用代理、自定义规则、命中模拟、`.srs` 规则集更新、DNS 覆写与 FakeIP/RealIP 切换。
- **扫码与多端互通**：支持相机实时扫码与相册识图导入、节点二维码分享、以及与 Windows 端 100% 字节级兼容的 `.glintbox.json` 明文与 PBKDF2-SHA256 + AES-256-GCM 加密备份导入导出。
- **应用内更新**：自动匹配设备 CPU 架构的 `.apk` 下载并完成 SHA-256 校验后安装。

## 下载安装

前往 [GitHub Releases](https://github.com/lonleo2801/GlintBox/releases/latest) 下载对应平台安装包：
- **Windows (x64)**：`GlintBox-Setup-*-win-x64.exe`
- **Android**：按设备架构选择 `GlintBox-*-android-arm64-v8a.apk`、`armeabi-v7a.apk`、`x86_64.apk` 或通用包 `GlintBox-*-android-universal.apk`

## 从源码构建

### 1. 构建 Windows 端
- 环境要求：Windows 10/11 (x64)、[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)、可选 [Inno Setup 6](https://jrsoftware.org/isinfo.php)。
- 将 `sing-box.exe`（`v1.14.8` windows-amd64）放入 `windows/assets/core/sing-box.exe`：
```powershell
dotnet build windows\GlintBox.sln -c Release
dotnet test windows\GlintBox.sln -c Release --no-build
powershell -ExecutionPolicy Bypass -File windows\installer\build-installer.ps1 -Version 1.1.0
```
产物输出至 `windows\installer\output\`。

### 2. 构建 Android 端
- 环境要求：OpenJDK 17、Android SDK (API 35) & NDK r28、Go 1.26.11（仅当本地从源码编 `libbox.aar` 时需要）。
- 将编译好的 `libbox.aar` 放入 `android/app/libs/libbox.aar`，在 `android/local.properties` 配置 `sdk.dir`（以及可选的 `signing.*` Release 签名参数）后执行：
```powershell
cd android
.\gradlew.bat testDebugUnitTest
.\gradlew.bat assembleRelease
```
APK 产物输出至 `android\app\build\outputs\apk\release\`。

### 3. GitHub Actions Release 签名 Secrets（推荐）
为保证 GitHub Actions 云端产出的 Android Release APK 具备统一正式签名以支持应用内覆盖更新，可在仓库 Secrets 中配置：
- `ANDROID_KEYSTORE_BASE64`：`.jks` 签名文件的 Base64 编码字符串
- `ANDROID_KEYSTORE_PASSWORD`：Keystore 密码
- `ANDROID_KEY_ALIAS`：密钥别名
- `ANDROID_KEY_PASSWORD`：密钥密码

## 开源许可与致谢

- 本项目基于 [MIT License](LICENSE) 开源。
- 核心代理引擎基于 [SagerNet/sing-box](https://github.com/SagerNet/sing-box)。
- Windows 桌面 UI 框架基于 [WPF-UI](https://github.com/lepoco/wpfui)。
- Android UI 框架基于 Jetpack Compose & Material 3。
