# GlintBox

**简体中文** | [English](README_EN.md)

面向 Windows 11 的 `sing-box` 桌面代理客户端，基于 **.NET 9 + WPF-UI** 构建，提供订阅与节点管理、分流规则、DNS 覆写、WFP 断网保护与 GitHub Release 自动更新。

## 主要特性

- **节点与订阅管理**
  - 支持常见节点 URI、Base64 订阅、Clash YAML 与 sing-box JSON 导入。
  - 支持随时重命名已导入订阅、批量延迟测试、真实地区识别、串行测速、收藏星标与单节点参数编辑。
- **分流与预设**
  - 支持 `规则分流 / 全局 / 直连` 模式切换，内置 Claude/AI 常用预设与本地 `.srs` 规则集更新及命中模拟。
- **连接守护与防泄漏**
  - 支持系统代理与 TUN 虚拟网卡、自定义 DNS 覆写、断线自动重连守护以及基于 Windows Filtering Platform (WFP) 的断网保护（手动断开及未建立 VPN 前亦持续生效）。
- **实时监控与快捷控制**
  - 支持实时流量速率监控、连接去向查看、脱敏日志导出、配置加密备份/恢复、桌面悬浮网速条与系统托盘快捷控制。
- **覆盖安装与自动更新**
  - Windows 安装程序自动检测历史安装路径并在覆盖安装时保留用户配置（订阅、节点与设置）。
  - 每次运行首次通过代理节点连通外网后自动检查 GitHub Release 新版本，仅当存在更新时在主窗口标题栏显示 `Update` 胶囊，支持一键下载、SHA-256 校验、静默覆盖安装并自动重启。

## 从源码构建

### 环境要求

- Windows 10 / 11 (x64)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- （可选，仅构建安装程序需要）[Inno Setup 6](https://jrsoftware.org/isinfo.php)

### 准备 sing-box 内核

仓库不直接提交体积较大的二进制内核文件。构建或打包前，请从 [SagerNet/sing-box Releases](https://github.com/SagerNet/sing-box/releases) 下载对应 Windows amd64 版本（当前默认针对 `v1.14.8`），并将其中的 `sing-box.exe` 放到：

```text
assets/core/sing-box.exe
```

### 编译与测试

```powershell
dotnet build GlintBox.sln -c Release
dotnet test GlintBox.sln -c Release --no-build
```

### 打包 Windows 安装包

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.0.0
```

产物将生成于 `installer\output\`：
- `GlintBox-Setup-1.0.0-win-x64.exe`
- `SHA256SUMS.txt`

## 自动发布工作流

仓库包含 `.github/workflows/release.yml`：推送 `v*` 标签（例如 `git tag -a v1.0.0 -m "发布说明" && git push origin v1.0.0`）或在 GitHub Actions 手动触发工作流时，CI 会自动拉取 `sing-box` Windows amd64 内核、运行测试、编译发布并生成安装包与 `SHA256SUMS.txt` 上传至对应 GitHub Release；使用附注标签（`git tag -a`）时，标签正文将直接作为 Release 发布说明。

## 开源许可与致谢

- 本项目基于 [MIT License](LICENSE) 开源。
- 核心代理引擎基于 [SagerNet/sing-box](https://github.com/SagerNet/sing-box)。
- 桌面 UI 框架基于 [WPF-UI](https://github.com/lepoco/wpfui)。
