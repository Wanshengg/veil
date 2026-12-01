#!/usr/bin/env bash
# Install anti-TSPU nfqws desync on the RU relay for the veil cascade.
# Usage: FI_IP=<fi-exit-ip> SE_IP=<se-exit-ip> bash install.sh
# Run as root on the RU relay (full VM with NFQUEUE support).
set -euo pipefail

: "${FI_IP:?set FI_IP to the Finland exit IP}"
: "${SE_IP:?set SE_IP to the Sweden exit IP}"
ZAPRET_VER="${ZAPRET_VER:-v72.13}"
HERE="$(cd "$(dirname "$0")" && pwd)"

if [ "$(id -u)" -ne 0 ]; then echo "run as root" >&2; exit 1; fi

# 1. static nfqws binary (linux-x86_64) from the zapret release
if [ ! -x /opt/nfqws ]; then
  tmp="$(mktemp -d)"
  url="https://github.com/bol-van/zapret/releases/download/${ZAPRET_VER}/zapret-${ZAPRET_VER}.tar.gz"
  echo "downloading $url"
  curl -fsSL --max-time 180 -o "$tmp/zapret.tar.gz" "$url"
  tar xzf "$tmp/zapret.tar.gz" -C "$tmp" "zapret-${ZAPRET_VER}/binaries/linux-x86_64/nfqws"
  install -m 0755 "$tmp/zapret-${ZAPRET_VER}/binaries/linux-x86_64/nfqws" /opt/nfqws
  rm -rf "$tmp"
fi
/opt/nfqws --version | head -1

# 2. render the systemd unit with the exit IPs
sed -e "s/@FI_IP@/${FI_IP}/g" -e "s/@SE_IP@/${SE_IP}/g" \
  "$HERE/zapret-cascade.service.template" > /etc/systemd/system/zapret-cascade.service

# 3. enable + start (ExecStartPre adds the NFQUEUE rules, --queue-bypass = fail-open)
systemctl daemon-reload
systemctl enable --now zapret-cascade.service
sleep 2
systemctl is-active zapret-cascade
iptables -t mangle -S OUTPUT | grep NFQUEUE || true
echo "zapret-cascade installed; sustained cascade traffic is now desynced."
