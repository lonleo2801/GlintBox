#!/usr/bin/env bash
set -euo pipefail

# One-click installer for GlintBox Relay Server on Ubuntu/Debian VPS (GCP e2-micro / e2-small).
# Usage:
#   sudo bash install-relay.sh [--port 19790] [--token <secret>] [--binary /path/to/GlintBox.RelayServer]

PORT="19790"
TOKEN=""
BINARY_PATH=""
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RELAY_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --port) PORT="$2"; shift 2 ;;
    --token) TOKEN="$2"; shift 2 ;;
    --binary) BINARY_PATH="$2"; shift 2 ;;
    *) echo "Unknown arg: $1"; exit 1 ;;
  esac
done

if [[ $EUID -ne 0 ]]; then
  echo "Please run as root (sudo bash install-relay.sh)"
  exit 1
fi

if [[ -z "${TOKEN}" ]]; then
  if command -v openssl >/dev/null 2>&1; then
    TOKEN="$(openssl rand -hex 24)"
  else
    TOKEN="$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  fi
fi

id -u glintrelay >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin glintrelay

if [[ -n "${BINARY_PATH}" && -f "${BINARY_PATH}" ]]; then
  install -m 0755 "${BINARY_PATH}" /usr/local/bin/glintbox-relay
elif [[ -f "${SCRIPT_DIR}/GlintBox.RelayServer" ]]; then
  install -m 0755 "${SCRIPT_DIR}/GlintBox.RelayServer" /usr/local/bin/glintbox-relay
elif command -v dotnet >/dev/null 2>&1 && [[ -f "${RELAY_ROOT}/GlintBox.RelayServer/GlintBox.RelayServer.csproj" ]]; then
  dotnet publish "${RELAY_ROOT}/GlintBox.RelayServer/GlintBox.RelayServer.csproj" -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o /tmp/glintbox-relay-pub
  install -m 0755 /tmp/glintbox-relay-pub/GlintBox.RelayServer /usr/local/bin/glintbox-relay
  rm -rf /tmp/glintbox-relay-pub
else
  echo "Error: Provide --binary /path/to/GlintBox.RelayServer or install .NET 9 SDK first."
  exit 1
fi

cat > /etc/glintbox-relay.env <<EOF
GLINTBOX_RELAY_PORT=${PORT}
GLINTBOX_RELAY_UDP_PORT=${PORT}
GLINTBOX_RELAY_TOKEN=${TOKEN}
GLINTBOX_RELAY_LISTEN_IP=::
GLINTBOX_RELAY_MAX_TUNNELS=64
EOF
chmod 600 /etc/glintbox-relay.env

install -m 0644 "${SCRIPT_DIR}/glintbox-relay.service" /etc/systemd/system/glintbox-relay.service
systemctl daemon-reload
systemctl enable --now glintbox-relay

if command -v ufw >/dev/null 2>&1 && ufw status | grep -q "Status: active"; then
  ufw allow "${PORT}/tcp"
  ufw allow "${PORT}/udp"
fi

echo ""
echo "=============================================="
echo " GlintBox Relay Server installed and running! "
echo " Port  : ${PORT} (TCP + UDP)"
echo " Token : ${TOKEN}"
echo " Check : systemctl status glintbox-relay"
echo "=============================================="
