# GlintBox 远程桌面自建信令与加密中继服务 (`GlintBox.RelayServer`)

用于在局域网无法直连时，配合 GlintBox Windows 端与 Android 端实现**跨网络发现 + 公网 IPv6 直连 + Zero-Trust 端到端加密中继**。

## 安全架构说明
- **零信任加密**：VPS 中继仅负责信令登记与盲转发 TCP 字节流；电脑与手机/另一台电脑之间的 **TLS 1.3 + ECDSA P-256 双向认证与 H.264/AAC/键鼠/剪贴板流均端到端加密**，VPS 无法解密任何画面或按键内容。
- **不发送明文密钥**：所有信令与建链请求基于 `nonce + HMAC-SHA256` 认证，共享密钥不会以明文在网络中传输。
- **节省 VPS 流量**：客户端按 **1. 局域网直连 → 2. 公网 IPv6 直连 → 3. VPS 加密中继** 自动三级探测，只有前两级不通时才走 VPS，中继模式默认限制码率为 3 Mbps 以保护 GCP 出站流量额度。

---

## 推荐 Google Cloud (GCP) 配置
- **机型**：`e2-micro` 或 `e2-small`（内存占用约 25–40 MB，双栈 IPv4/IPv6）
- **系统**：Ubuntu 24.04 LTS / Debian 12
- **地区**：台湾 (`asia-east1`)、香港 (`asia-east2`) 或东京 (`asia-northeast1`)
- **网络层级**：**Standard Tier（标准层级）** —— GCP 赠金使用标准层级流量单价更低，且直连国内延迟更稳
- **防火墙端口**（在 GCP VPC 防火墙放行）：
  - `TCP: 19790`（或自定义如 `443`，用于信令与加密中继）
  - `UDP: 19790`（可选，用于公网端点探测）

---

## 部署方式 A：直接上传单文件二进制（最简单，无需在 VPS 安装 .NET 或 Docker）

1. 在 Windows 本机编译 Linux 单文件可执行程序：
   ```powershell
   dotnet publish relay-server\GlintBox.RelayServer\GlintBox.RelayServer.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o relay-server\dist\linux-x64
   ```
2. 将 `relay-server/dist/linux-x64/GlintBox.RelayServer` 与 `relay-server/deploy/` 上传到 VPS：
   ```bash
   sudo bash install-relay.sh --port 19790 --token "换成你自己的强密码"
   ```
3. 查看运行状态：
   ```bash
   sudo systemctl status glintbox-relay
   sudo journalctl -u glintbox-relay -f
   ```

## 部署方式 B：Docker Compose

```bash
cd relay-server
cat > .env <<EOF
GLINTBOX_RELAY_PORT=19790
GLINTBOX_RELAY_UDP_PORT=19790
GLINTBOX_RELAY_TOKEN=换成你自己的强密码
EOF
docker compose up -d --build
```

---

## 客户端填入格式
在 GlintBox Windows「远程桌面 -> 本机被控 -> 跨网直连与 VPS 中继」或 Android「远程桌面 -> 中继设置」填入：
- **服务器地址**：`你的VPS公网IP:19790` 或 `relay.yourdomain.com:19790`
- **访问密钥**：部署时设置的 `--token`

配置好后，被控端生成的**配对二维码/链接**会自动携带该中继配置，手机扫码或另一台电脑粘贴后会自动同步，无需重复手动输入。
