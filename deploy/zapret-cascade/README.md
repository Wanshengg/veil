# zapret-cascade — anti-TSPU desync for the RU relay hop

The foreign exits (FI/SE) are reached **only through the RU relay (SPB)**. Under
sustained load the RU border DPI (TSPU) drops the forwarded TLS ClientHello /
stalls the flow: single probes pass, but a real download dies after ~15-20 s and
recovers only after a cooldown. Both exits degrade together because the shared
choke point is the RU->foreign hop, not the client and not the exit server.

Fix: run `nfqws` (from bol-van/zapret) **on the RU relay** and desync the
ClientHello of the relay->exit traffic only. NFQUEUE rules match just the exit
IPs + upstream ports, so nothing else is touched. `--queue-bypass` keeps traffic
flowing if nfqws is ever down (fail-open for the relay, no black hole).

Verified: sustained 25-60 s downloads hold without stalling, FI ~23-28 Mbit/s,
SE ~18-23 Mbit/s, speedtest.net 200 on both exits.

## Install (on the RU relay, as root)

```sh
FI_IP=<exit-fi-ip> SE_IP=<exit-se-ip> bash install.sh
```

`install.sh` downloads the static linux-x86_64 `nfqws` from the zapret release,
installs `/opt/nfqws`, renders the systemd unit with the exit IPs, and enables
`zapret-cascade.service` (survives reboot).

## Strategy

```
nfqws --qnum=200 --dpi-desync=fake,multisplit \
      --dpi-desync-split-pos=1,midsld --dpi-desync-fooling=badseq,md5sig
```

`fake,multisplit` splits the ClientHello and sends a decoy the DPI sees but the
real server ignores (bad seq / md5sig). If a future TSPU wave needs a different
strategy, edit `ExecStart` in the unit and `systemctl restart zapret-cascade`.

## Undo

```sh
systemctl disable --now zapret-cascade.service   # ExecStopPost removes the rules
```

## Notes

- Requires a full VM (KVM) with `/dev/net/tun` and NFQUEUE support — not an
  OpenVZ/LXC container without those.
- 1 vCPU is enough; nfqws only inspects the queued cascade packets.
- This is a server-side fix: it stabilises the cascade for **every** client
  version, no app update required.
