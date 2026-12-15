#!/usr/bin/env bash
# Local LiveKit server for the voice spike without Docker (task 0.6).
# WebRTC clients do not offer loopback candidates, so media listens on this machine's primary IPv4 as well
# as 127.0.0.1. Joining a room still needs a JWT signed with LIVEKIT_API_SECRET from .env.
# Usage: infra/livekit/run-local.sh [path-to-livekit-server]
set -euo pipefail
cd "$(dirname "$0")/../.."
set -a; . ./.env; set +a
BIN="${1:-${LIVEKIT_SERVER_BIN:-livekit-server}}"
# UDP connect sends no packet; it only selects the outgoing interface (192.0.2.1 is TEST-NET-1).
LAN_IP="$(python -c 'import socket; s=socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.connect(("192.0.2.1", 9)); print(s.getsockname()[0])')"
export LIVEKIT_KEYS="${LIVEKIT_API_KEY}: ${LIVEKIT_API_SECRET}"
exec "$BIN" --bind 127.0.0.1 --bind "$LAN_IP" --node-ip "$LAN_IP" --udp-port 7882
